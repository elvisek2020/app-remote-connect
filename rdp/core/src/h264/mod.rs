//! H.264 v grafickém kanálu přes dekodér systému.
//!
//! Kanál si bere roviny YUV a na barvy je převádí sám podle MS-RDPEGFX 3.3.8.3: vždy BT.709 v plném rozsahu, ať hlavička
//! obrazu říká cokoli. Dekodéry proto vracejí hodnoty přesně tak, jak v obrazu jsou, což potřebuje i AVC444.

#[cfg(target_vendor = "apple")]
#[path = "apple.rs"]
mod platform;

#[cfg(windows)]
mod platform {
    use ironrdp_egfx::decode::{H264Decoder, YuvMatrix};
    use ironrdp_egfx_native::MediaFoundationH264Decoder;

    pub fn decoder() -> Option<Box<dyn H264Decoder>> {
        Some(Box::new(MediaFoundationH264Decoder::new(YuvMatrix::Bt709Full).ok()?))
    }
}

#[cfg(not(any(target_vendor = "apple", windows)))]
mod platform {
    pub fn decoder() -> Option<Box<dyn ironrdp_egfx::decode::H264Decoder>> {
        None
    }
}

#[cfg(all(test, target_vendor = "apple"))]
mod pcm;

use std::sync::{Arc, OnceLock};

use ironrdp_client::h264::H264DecoderFactory;
use ironrdp_egfx::decode::{DecodedFrame, DecoderError, DecoderResult, H264Decoder, Yuv420Frame};

use crate::statistics::Statistics;

/// Režim obrazu, stejné hodnoty jsou v `remote_rdp.h`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Graphics {
    Classic,
    Pipeline,
    H264,
}

impl Graphics {
    pub fn new(value: u32) -> Self {
        match value {
            1 => Self::Pipeline,
            2 => Self::H264,
            _ => Self::Classic,
        }
    }
}

/// Zjišťuje se jednou, založením dekodéru. Ve Windows to může trvat i sekundy.
pub fn is_available() -> bool {
    static AVAILABLE: OnceLock<bool> = OnceLock::new();
    *AVAILABLE.get_or_init(|| platform::decoder().is_some())
}

/// Dodává se i bez H.264: jinak by se nepoznalo, že server grafický kanál opravdu otevřel.
pub fn factory(graphics: Graphics, statistics: Arc<Statistics>) -> H264DecoderFactory {
    H264DecoderFactory::new(move || {
        let decoder = (graphics == Graphics::H264).then(platform::decoder).flatten();
        Some(Box::new(Observed { decoder, statistics: Arc::clone(&statistics) }))
    })
}

/// Dekodér, o kterém měření ví. Bez skutečného dekodéru se hlásí jako nepřipravený a kanál pak H.264 serveru nenabídne.
struct Observed {
    decoder: Option<Box<dyn H264Decoder>>,
    statistics: Arc<Statistics>,
}

impl Observed {
    fn observe<T>(&mut self, decode: impl FnOnce(&mut dyn H264Decoder) -> DecoderResult<T>) -> DecoderResult<T> {
        let result = match &mut self.decoder {
            Some(decoder) => decode(decoder.as_mut()),
            None => Err(DecoderError::msg("dekodér H.264 chybí")),
        };
        self.statistics.decoded(result.is_ok());
        result
    }
}

impl H264Decoder for Observed {
    fn decode(&mut self, data: &[u8]) -> DecoderResult<DecodedFrame> {
        self.observe(|decoder| decoder.decode(data))
    }

    fn decode_yuv420(&mut self, data: &[u8]) -> DecoderResult<Yuv420Frame> {
        self.observe(|decoder| decoder.decode_yuv420(data))
    }

    fn decode_yuv420_into(&mut self, data: &[u8], out: &mut Yuv420Frame) -> DecoderResult<()> {
        self.observe(|decoder| decoder.decode_yuv420_into(data, out))
    }

    fn supports_yuv420(&self) -> bool {
        self.decoder.as_ref().is_some_and(|decoder| decoder.supports_yuv420())
    }

    fn wait_until_ready(&mut self) -> bool {
        self.statistics.pipeline_opened();
        self.decoder.as_mut().is_some_and(|decoder| decoder.wait_until_ready())
    }

    fn reset(&mut self) {
        if let Some(decoder) = &mut self.decoder {
            decoder.reset();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unknown_modes_keep_the_classic_picture() {
        assert_eq!([0, 1, 2, 3, u32::MAX].map(Graphics::new), [Graphics::Classic, Graphics::Pipeline, Graphics::H264, Graphics::Classic, Graphics::Classic]);
    }

    #[test]
    fn without_h264_the_channel_is_noticed_but_offers_no_decoder() {
        let statistics = Arc::new(Statistics::default());
        let mut decoder = factory(Graphics::Pipeline, Arc::clone(&statistics)).create().unwrap();
        statistics.updated();
        assert_eq!(statistics.encoding(), 1);
        assert!(!decoder.wait_until_ready());
        assert!(!decoder.supports_yuv420());
        statistics.updated();
        assert_eq!(statistics.encoding(), 2);
        assert!(decoder.decode_yuv420(&[0, 0, 0, 1, 0x65]).is_err());
    }
}
