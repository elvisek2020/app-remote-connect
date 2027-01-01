//! Dekodér VideoToolbox, volaný přímo přes jeho rozhraní v C. Data jsou ze serveru, takže nedůvěryhodná: než se předají
//! systému, ověří se parametry obrazu i jeho rozměry, a co systém vrátí, se čte jen v ověřených mezích.

use std::collections::BTreeMap;
use std::ffi::{c_int, c_void};
use std::ptr::{NonNull, null, null_mut};

use ironrdp_egfx::annex_b::{AccessUnit, NalUnits, ParameterSets, SequenceParameterSet, nal_unit_type};
use ironrdp_egfx::decode::{DecodedFrame, DecoderError, DecoderResult, H264Decoder, Yuv420Frame};
use ironrdp_egfx::pdu::{avc_to_annex_b_into, is_avc_format};

/// Větší plochu protokol ani nepřipouští.
const MAXIMUM_SIDE: u32 = 8192;
/// Parametry a oddělovač snímků. Do dat pro VideoToolbox nepatří, parametry dostává zvlášť.
const NAL_SPS: u8 = 7;
const NAL_PPS: u8 = 8;
const NAL_DELIMITER: u8 = 9;

type Ref = *const c_void;
type Status = i32;

const NO_ERROR: Status = 0;
/// `420v` a `420f`: jas a prokládaná barva, v omezeném a plném rozsahu.
const VIDEO_RANGE: u32 = 0x3432_3076;
const FULL_RANGE: u32 = 0x3432_3066;
const NUMBER_SINT32: isize = 3;
const ASSURE_MEMORY_NOW: u32 = 1;
const LOCK_READ_ONLY: u64 = 1;

#[repr(C)]
#[derive(Clone, Copy)]
struct Time {
    value: i64,
    timescale: i32,
    flags: u32,
    epoch: i64,
}

type OutputCallback = extern "C" fn(*mut c_void, *mut c_void, Status, u32, Ref, Time, Time);

#[repr(C)]
struct CallbackRecord {
    callback: OutputCallback,
    context: *mut c_void,
}

#[link(name = "CoreFoundation", kind = "framework")]
unsafe extern "C" {
    static kCFTypeDictionaryKeyCallBacks: c_void;
    static kCFTypeDictionaryValueCallBacks: c_void;
    static kCFBooleanTrue: Ref;
    fn CFRelease(object: Ref);
    fn CFNumberCreate(allocator: Ref, kind: isize, value: *const c_void) -> Ref;
    fn CFDictionaryCreate(allocator: Ref, keys: *const Ref, values: *const Ref, count: isize, key_callbacks: Ref, value_callbacks: Ref) -> Ref;
}

#[link(name = "CoreMedia", kind = "framework")]
unsafe extern "C" {
    fn CMVideoFormatDescriptionCreateFromH264ParameterSets(
        allocator: Ref, count: usize, sets: *const *const u8, sizes: *const usize, length_bytes: c_int, format: *mut Ref,
    ) -> Status;
    fn CMBlockBufferCreateWithMemoryBlock(
        allocator: Ref, memory: *mut c_void, length: usize, memory_allocator: Ref, source: *const c_void, offset: usize, data_length: usize, flags: u32,
        buffer: *mut Ref,
    ) -> Status;
    fn CMBlockBufferReplaceDataBytes(source: *const c_void, buffer: Ref, offset: usize, length: usize) -> Status;
    fn CMSampleBufferCreateReady(
        allocator: Ref, data: Ref, format: Ref, samples: isize, timings: isize, timing: *const c_void, sizes: isize, size: *const usize, sample: *mut Ref,
    ) -> Status;
}

#[link(name = "CoreVideo", kind = "framework")]
unsafe extern "C" {
    static kCVPixelBufferPixelFormatTypeKey: Ref;
    fn CVPixelBufferLockBaseAddress(buffer: Ref, flags: u64) -> i32;
    fn CVPixelBufferUnlockBaseAddress(buffer: Ref, flags: u64) -> i32;
    fn CVPixelBufferGetPixelFormatType(buffer: Ref) -> u32;
    fn CVPixelBufferGetWidth(buffer: Ref) -> usize;
    fn CVPixelBufferGetHeight(buffer: Ref) -> usize;
    fn CVPixelBufferGetPlaneCount(buffer: Ref) -> usize;
    fn CVPixelBufferGetBaseAddressOfPlane(buffer: Ref, plane: usize) -> *const u8;
    fn CVPixelBufferGetBytesPerRowOfPlane(buffer: Ref, plane: usize) -> usize;
    fn CVPixelBufferGetHeightOfPlane(buffer: Ref, plane: usize) -> usize;
}

#[link(name = "VideoToolbox", kind = "framework")]
unsafe extern "C" {
    static kVTDecompressionPropertyKey_RealTime: Ref;
    fn VTDecompressionSessionCreate(
        allocator: Ref, format: Ref, decoder: Ref, attributes: Ref, callback: *const CallbackRecord, session: *mut Ref,
    ) -> Status;
    fn VTDecompressionSessionDecodeFrame(session: Ref, sample: Ref, flags: u32, frame: *mut c_void, info: *mut u32) -> Status;
    fn VTDecompressionSessionWaitForAsynchronousFrames(session: Ref) -> Status;
    fn VTDecompressionSessionCanAcceptFormatDescription(session: Ref, format: Ref) -> u8;
    fn VTDecompressionSessionInvalidate(session: Ref);
    fn VTSessionSetProperty(session: Ref, key: Ref, value: Ref) -> Status;
}

/// Objekt systému, který se uvolní sám.
struct Object(NonNull<c_void>);

// SAFETY: použité objekty smí přecházet mezi vlákny, systém vyžaduje jen to, aby s nimi nepracovala dvě naráz.
unsafe impl Send for Object {}

impl Object {
    /// Převezme objekt z funkce `create`, která ho vytváří.
    fn create(what: &str, create: impl FnOnce(*mut Ref) -> Status) -> DecoderResult<Self> {
        let mut object = null();
        let status = create(&mut object);
        match NonNull::new(object.cast_mut()) {
            Some(object) if status == NO_ERROR => Ok(Self(object)),
            _ => Err(DecoderError::msg(format!("{what}: chyba {status}"))),
        }
    }

    fn get(&self) -> Ref {
        self.0.as_ptr()
    }
}

impl Drop for Object {
    fn drop(&mut self) {
        // SAFETY: objekt je vlastní a už se nepoužije.
        unsafe { CFRelease(self.get()) }
    }
}

/// Dekodér systému pro jeden formát obrazu.
struct Session(Object);

impl Session {
    fn new(format: &Object, pixel_format: u32) -> DecoderResult<Self> {
        let attributes = pixel_format_attributes(pixel_format)?;
        let record = CallbackRecord { callback: take_picture, context: null_mut() };
        // SAFETY: všechny objekty po dobu volání platí, funkce si z nich nechá, co potřebuje.
        let session = Object::create("dekodér H.264", |session| unsafe {
            VTDecompressionSessionCreate(null(), format.get(), null(), attributes.get(), &record, session)
        })?;
        // Jen nápověda, na výsledku nezáleží.
        // SAFETY: platná relace dekodéru a stálé hodnoty systému.
        unsafe { VTSessionSetProperty(session.get(), kVTDecompressionPropertyKey_RealTime, kCFBooleanTrue) };
        Ok(Self(session))
    }

    fn accepts(&self, format: &Object) -> bool {
        // SAFETY: platná relace dekodéru i popis formátu.
        unsafe { VTDecompressionSessionCanAcceptFormatDescription(self.0.get(), format.get()) != 0 }
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        // SAFETY: platná relace dekodéru, po zneplatnění se jen uvolní.
        unsafe { VTDecompressionSessionInvalidate(self.0.get()) }
    }
}

fn pixel_format_attributes(pixel_format: u32) -> DecoderResult<Object> {
    let missing = || DecoderError::msg("nastavení dekodéru H.264 se nepodařilo vytvořit");
    // SAFETY: číslo se zkopíruje během volání.
    let number = unsafe { CFNumberCreate(null(), NUMBER_SINT32, (&raw const pixel_format).cast()) };
    let number = Object(NonNull::new(number.cast_mut()).ok_or_else(missing)?);
    // SAFETY: stálá hodnota systému.
    let keys = [unsafe { kCVPixelBufferPixelFormatTypeKey }];
    let values = [number.get()];
    // SAFETY: obě pole mají jeden prvek a slovník si prvky podrží.
    let dictionary = unsafe {
        CFDictionaryCreate(null(), keys.as_ptr(), values.as_ptr(), 1, &raw const kCFTypeDictionaryKeyCallBacks, &raw const kCFTypeDictionaryValueCallBacks)
    };
    Ok(Object(NonNull::new(dictionary.cast_mut()).ok_or_else(missing)?))
}

/// Proud od posledního klíčového snímku.
struct Stream {
    sps: Vec<u8>,
    pps: BTreeMap<u8, Vec<u8>>,
    pixel_format: u32,
    // Relace dekodéru se musí uvolnit dřív než formát.
    session: Session,
    format: Object,
}

fn format(sps: &[u8], pps: &BTreeMap<u8, Vec<u8>>) -> DecoderResult<Object> {
    let sets: Vec<&[u8]> = std::iter::once(sps).chain(pps.values().map(Vec::as_slice)).collect();
    let pointers: Vec<*const u8> = sets.iter().map(|set| set.as_ptr()).collect();
    let sizes: Vec<usize> = sets.iter().map(|set| set.len()).collect();
    // SAFETY: ukazatele a délky popisují platná pole, která si funkce zkopíruje.
    Object::create("parametry H.264", |format| unsafe {
        CMVideoFormatDescriptionCreateFromH264ParameterSets(null(), sets.len(), pointers.as_ptr(), sizes.as_ptr(), 4, format)
    })
}

impl Stream {
    fn new(sps: &[u8], pps: BTreeMap<u8, Vec<u8>>, parameters: &SequenceParameterSet) -> DecoderResult<Self> {
        if parameters.width > MAXIMUM_SIDE || parameters.height > MAXIMUM_SIDE {
            return Err(DecoderError::msg("obraz H.264 je moc velký"));
        }
        // Stejný rozsah, jaký uvádí obraz: systém pak hodnoty nepřepočítává. Bez údaje platí omezený.
        let pixel_format = if parameters.full_range == Some(true) { FULL_RANGE } else { VIDEO_RANGE };
        let format = format(sps, &pps)?;
        Ok(Self { sps: sps.to_vec(), pps, pixel_format, session: Session::new(&format, pixel_format)?, format })
    }

    /// Jiné parametry obrazu uprostřed proudu. Dekodér, který je nepřijme, by musel začít znovu od klíčového snímku.
    fn change(&mut self, pps: BTreeMap<u8, Vec<u8>>) -> DecoderResult<bool> {
        if pps != self.pps {
            let format = format(&self.sps, &pps)?;
            if !self.session.accepts(&format) {
                return Ok(false);
            }
            (self.pps, self.format) = (pps, format);
        }
        Ok(true)
    }
}

/// Dekodér jednoho proudu, tedy jedné plochy.
#[derive(Default)]
pub struct VideoToolbox {
    sets: ParameterSets,
    stream: Option<Stream>,
    // Paměť, která se používá pro každý snímek znovu.
    annex_b: Vec<u8>,
    sample: Vec<u8>,
    chroma: [Vec<u8>; 2],
}

pub fn decoder() -> Option<Box<dyn H264Decoder>> {
    // Parametry obyčejného obrazu 1920 × 1088. Bez dekodéru pro něj nemá smysl H.264 serveru nabízet.
    const SPS: [u8; 9] = [0x67, 0x42, 0xC0, 0x28, 0xDA, 0x01, 0xE0, 0x08, 0x99];
    const PPS: [u8; 4] = [0x68, 0xCE, 0x38, 0x80];
    Stream::new(&SPS, BTreeMap::from([(0, PPS.to_vec())]), &SequenceParameterSet::parse(&SPS)?).ok()?;
    Some(Box::new(VideoToolbox::default()))
}

fn owned(sets: &BTreeMap<u8, &[u8]>) -> BTreeMap<u8, Vec<u8>> {
    sets.iter().map(|(id, set)| (*id, set.to_vec())).collect()
}

/// Nastaví proud podle parametrů, které snímek přinesl.
fn follow(stream: &mut Option<Stream>, sets: &mut ParameterSets, unit: &AccessUnit<'_>) -> DecoderResult<()> {
    sets.update(unit);
    if !unit.idr {
        if let Some(current) = stream.as_mut().filter(|_| !unit.pps.is_empty()) {
            let mut pps = current.pps.clone();
            pps.extend(owned(&unit.pps));
            if !current.change(pps)? {
                *stream = None;
            }
        }
        return Ok(());
    }
    let invalid = || DecoderError::msg("klíčový snímek H.264 nemá platné parametry");
    let key = sets.key_access_unit(unit).ok_or_else(invalid)?;
    let complete = AccessUnit::parse(&key.data);
    let sps = complete.sps.values().find(|sps| SequenceParameterSet::parse(sps) == Some(key.sps)).ok_or_else(invalid)?;
    let pps = owned(&complete.pps);
    if let Some(current) = stream.as_mut().filter(|current| current.sps == *sps)
        && current.change(pps.clone())?
    {
        return Ok(());
    }
    // Starý dekodér nejdřív uvolnit, zařízení jich má jen pár.
    *stream = None;
    *stream = Some(Stream::new(sps, pps, &key.sps)?);
    Ok(())
}

impl VideoToolbox {
    fn decode_into(&mut self, data: &[u8], out: &mut Yuv420Frame) -> DecoderResult<()> {
        let data = if is_avc_format(data) {
            avc_to_annex_b_into(data, &mut self.annex_b);
            &self.annex_b
        } else {
            data
        };
        follow(&mut self.stream, &mut self.sets, &AccessUnit::parse(data))?;
        let stream = self.stream.as_ref().ok_or_else(|| DecoderError::msg("obraz H.264 nezačal klíčovým snímkem"))?;

        self.sample.clear();
        for unit in NalUnits::new(data).filter(|unit| !matches!(nal_unit_type(unit), None | Some(NAL_SPS | NAL_PPS | NAL_DELIMITER))) {
            let length = u32::try_from(unit.len()).map_err(|_| DecoderError::msg("snímek H.264 je moc velký"))?;
            self.sample.extend_from_slice(&length.to_be_bytes());
            self.sample.extend_from_slice(unit);
        }
        if self.sample.is_empty() {
            return Err(DecoderError::msg("snímek H.264 je prázdný"));
        }
        let sample = sample(&self.sample, &stream.format)?;

        let mut output = Output { pixel_format: stream.pixel_format, frame: out, chroma: &mut self.chroma, result: Err(DecoderError::msg("dekodér H.264 nevrátil snímek")) };
        let session = stream.session.0.get();
        // Bez příznaků se dekóduje hned a v pořadí, v jakém snímky přišly.
        // SAFETY: platná relace dekodéru a snímek; `output` žije déle než všechna volání, na která se čeká hned potom.
        let status = unsafe { VTDecompressionSessionDecodeFrame(session, sample.get(), 0, (&raw mut output).cast(), null_mut()) };
        // SAFETY: platná relace dekodéru.
        unsafe { VTDecompressionSessionWaitForAsynchronousFrames(session) };
        let result = output.result;
        if status != NO_ERROR {
            // Relaci dekodéru systém ruší třeba při odchodu aplikace na pozadí. Nová začne dalším klíčovým snímkem.
            const SESSION_LOST: [Status; 2] = [-12903, -12911];
            if SESSION_LOST.contains(&status) {
                self.stream = None;
            }
            return Err(DecoderError::msg(format!("dekodér H.264: chyba {status}")));
        }
        result
    }
}

fn sample(data: &[u8], format: &Object) -> DecoderResult<Object> {
    // SAFETY: paměť si systém přidělí sám a hned.
    let buffer = Object::create("paměť pro snímek H.264", |buffer| unsafe {
        CMBlockBufferCreateWithMemoryBlock(null(), null_mut(), data.len(), null(), null(), 0, data.len(), ASSURE_MEMORY_NOW, buffer)
    })?;
    // SAFETY: cíl má přesně délku zdroje.
    let status = unsafe { CMBlockBufferReplaceDataBytes(data.as_ptr().cast(), buffer.get(), 0, data.len()) };
    if status != NO_ERROR {
        return Err(DecoderError::msg(format!("paměť pro snímek H.264: chyba {status}")));
    }
    let size = data.len();
    // SAFETY: jeden vzorek s jednou délkou a bez časů; objekty si vzorek podrží.
    Object::create("snímek H.264", |sample| unsafe {
        CMSampleBufferCreateReady(null(), buffer.get(), format.get(), 1, 0, null(), 1, &size, sample)
    })
}

/// Kam patří výsledek jednoho dekódování.
struct Output<'a> {
    pixel_format: u32,
    frame: &'a mut Yuv420Frame,
    chroma: &'a mut [Vec<u8>; 2],
    result: DecoderResult<()>,
}

extern "C" fn take_picture(_: *mut c_void, output: *mut c_void, status: Status, _: u32, image: Ref, _: Time, _: Time) {
    // SAFETY: je to `output` z `decode_into`, které na tohle volání čeká a mezitím s ním nepracuje.
    let Some(output) = (unsafe { output.cast::<Output<'_>>().as_mut() }) else { return };
    output.result = if status != NO_ERROR || image.is_null() {
        Err(DecoderError::msg(format!("snímek H.264 nejde rozbalit: chyba {status}")))
    } else {
        // SAFETY: obraz platí po dobu tohoto volání.
        unsafe { copy_picture(image, output) }
    };
}

/// # Safety
/// `image` je platný `CVPixelBuffer`.
unsafe fn copy_picture(image: Ref, output: &mut Output<'_>) -> DecoderResult<()> {
    // SAFETY: platný obraz, odemkne se níž.
    if unsafe { CVPixelBufferLockBaseAddress(image, LOCK_READ_ONLY) } != 0 {
        return Err(DecoderError::msg("snímek H.264 nejde přečíst"));
    }
    // SAFETY: platný a zamčený obraz.
    let result = unsafe { copy_planes(image, output) };
    // SAFETY: zámek z tohoto volání.
    unsafe { CVPixelBufferUnlockBaseAddress(image, LOCK_READ_ONLY) };
    result
}

/// # Safety
/// `image` je platný `CVPixelBuffer` zamčený pro čtení.
unsafe fn copy_planes(image: Ref, output: &mut Output<'_>) -> DecoderResult<()> {
    let unexpected = || DecoderError::msg("dekodér H.264 vrátil nečekaný obraz");
    // SAFETY: platný obraz.
    let (pixel_format, planes, width, height) = unsafe {
        (CVPixelBufferGetPixelFormatType(image), CVPixelBufferGetPlaneCount(image), CVPixelBufferGetWidth(image), CVPixelBufferGetHeight(image))
    };
    let (Ok(narrow_width), Ok(narrow_height)) = (u16::try_from(width), u16::try_from(height)) else { return Err(unexpected()) };
    if pixel_format != output.pixel_format || planes != 2 || width == 0 || height == 0 {
        return Err(unexpected());
    }
    let plane = |index: usize, row: usize, rows: usize| -> DecoderResult<(&[u8], usize)> {
        // SAFETY: platný a zamčený obraz, který má obě roviny.
        let (base, stride, available) = unsafe {
            (CVPixelBufferGetBaseAddressOfPlane(image, index), CVPixelBufferGetBytesPerRowOfPlane(image, index), CVPixelBufferGetHeightOfPlane(image, index))
        };
        if base.is_null() || stride < row || available < rows {
            return Err(unexpected());
        }
        // SAFETY: rovina má aspoň `rows` řádků po `stride` bajtech.
        Ok((unsafe { std::slice::from_raw_parts(base, stride * rows) }, stride))
    };
    let (columns, rows) = (width.div_ceil(2), height.div_ceil(2));
    let (luma, luma_stride) = plane(0, width, height)?;
    let (pairs, pairs_stride) = plane(1, columns * 2, rows)?;
    let [u, v] = &mut *output.chroma;
    u.clear();
    v.clear();
    for row in pairs.chunks_exact(pairs_stride) {
        u.extend(row[..columns * 2].chunks_exact(2).map(|pair| pair[0]));
        v.extend(row[..columns * 2].chunks_exact(2).map(|pair| pair[1]));
    }
    output.frame.refill(narrow_width, narrow_height, luma, luma_stride, u, v, columns)
}

impl H264Decoder for VideoToolbox {
    fn decode(&mut self, data: &[u8]) -> DecoderResult<DecodedFrame> {
        Ok(self.decode_yuv420(data)?.to_rgba())
    }

    fn decode_yuv420(&mut self, data: &[u8]) -> DecoderResult<Yuv420Frame> {
        let mut picture = Yuv420Frame::default();
        self.decode_into(data, &mut picture)?;
        Ok(picture)
    }

    fn decode_yuv420_into(&mut self, data: &[u8], out: &mut Yuv420Frame) -> DecoderResult<()> {
        self.decode_into(data, out)
    }

    fn supports_yuv420(&self) -> bool {
        true
    }

    fn reset(&mut self) {
        self.sets.clear();
        self.stream = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::h264::pcm::{Block, key_frame};

    const WIDTH: usize = 320;
    const HEIGHT: usize = 240;

    fn picture(full_range: Option<bool>, index: u32, block: impl Fn(u32, u32) -> Block) -> Vec<u8> {
        key_frame(20, 15, full_range, index, block)
    }

    fn decode(decoder: &mut VideoToolbox, data: &[u8]) -> DecoderResult<Yuv420Frame> {
        decoder.decode_yuv420(data)
    }

    #[test]
    fn values_come_out_exactly_as_the_stream_carries_them() {
        // Včetně hodnot mimo omezený rozsah, které by převod rozsahu ořízl.
        let block = |column: u32, row: u32| [u8::try_from(column * 13).unwrap(), 255 - u8::try_from(row).unwrap(), 3, 250];
        for full_range in [None, Some(false), Some(true)] {
            let mut decoder = VideoToolbox::default();
            for index in 0..3 {
                let frame = decode(&mut decoder, &picture(full_range, index, block)).unwrap();
                assert_eq!((usize::from(frame.width()), usize::from(frame.height())), (WIDTH, HEIGHT));
                for row in [0, 7, 8, 100, HEIGHT - 1] {
                    let expected: Vec<u8> = (0..WIDTH)
                        .map(|x| block(u32::try_from(x / 16).unwrap(), u32::try_from(row / 16).unwrap())[usize::from(row % 16 >= 8)])
                        .collect();
                    assert_eq!(frame.luma_row(row).unwrap(), expected, "{full_range:?}, řádek {row}");
                }
                assert!(frame.u_row(0).unwrap().iter().all(|value| *value == 3));
                assert!(frame.v_row(HEIGHT / 2 - 1).unwrap().iter().all(|value| *value == 250));
            }
        }
    }

    #[test]
    fn a_new_size_and_the_length_prefixed_form_are_followed() {
        let mut decoder = VideoToolbox::default();
        decode(&mut decoder, &picture(None, 0, |_, _| [80, 80, 128, 128])).unwrap();
        let larger = key_frame(40, 30, None, 1, |_, _| [90, 90, 128, 128]);
        let frame = decode(&mut decoder, &ironrdp_egfx::pdu::annex_b_to_avc(&larger)).unwrap();
        assert_eq!((frame.width(), frame.height()), (640, 480));
        assert_eq!(frame.luma_row(479).unwrap()[639], 90);
    }

    #[test]
    fn a_stream_has_to_start_with_a_key_frame() {
        let key = picture(None, 0, |_, _| [80, 80, 128, 128]);
        let slice = key.windows(5).position(|bytes| bytes == [0, 0, 0, 1, 0x65]).unwrap();
        let mut decoder = VideoToolbox::default();
        // Klíčový snímek bez parametrů.
        assert!(decode(&mut decoder, &key[slice..]).is_err());
        decode(&mut decoder, &key).unwrap();
        // Parametry už zná, podruhé chybět smí.
        decode(&mut decoder, &key[slice..]).unwrap();
        decoder.reset();
        assert!(decode(&mut decoder, &key[slice..]).is_err());
    }

    #[test]
    fn nonsense_is_refused_and_does_not_break_the_decoder() {
        let mut decoder = VideoToolbox::default();
        let huge = key_frame(513, 1, None, 0, |_, _| [0, 0, 0, 0]);
        let cut = &picture(None, 0, |_, _| [80, 80, 128, 128])[..40];
        for data in [&[][..], &[0, 0, 0, 1], &[0, 0, 0, 1, 0x67], &[0, 0, 0, 1, 0x65, 0xFF, 0xFF], &[1, 2, 3, 4, 5], &huge] {
            assert!(decode(&mut decoder, data).is_err());
        }
        // Useknutý snímek smí dekodér domalovat, jen nesmí spadnout.
        let _ = decode(&mut decoder, cut);
        decode(&mut decoder, &picture(None, 1, |_, _| [80, 80, 128, 128])).unwrap();
    }

    #[test]
    fn the_system_decoder_is_available() {
        assert!(decoder().is_some());
    }
}
