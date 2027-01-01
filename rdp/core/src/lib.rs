//! RDP pro aplikaci RemoteApps: relace IronRDP za malým rozhraním v C (`include/remote_rdp.h`).
//!
//! Každá relace běží na vlastním vlákně. Vstup jde přes neomezenou frontu, takže se neztratí uvolnění
//! klávesy ani tlačítka, i když je knihovna zrovna zahlcená. Pád uvnitř relace ji ukončí s chybou,
//! nepřenese se do aplikace.

mod clipboard;
mod disk;
mod h264;
mod outcome;
mod queue;
mod session;
mod statistics;

use std::ffi::{CStr, c_char, c_void};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::path::PathBuf;
use std::sync::Arc;

use ironrdp_pdu::input::fast_path::{FastPathInputEvent, KeyboardFlags, SynchronizeFlags};
use ironrdp_pdu::input::mouse::PointerFlags;
use ironrdp_pdu::input::mouse_x::PointerXFlags;
use ironrdp_pdu::input::{MousePdu, MouseXPdu};
use tokio::sync::mpsc::{UnboundedSender, unbounded_channel};

use h264::Graphics;
use outcome::Outcome;
use session::{Command, Options};
use statistics::Statistics;

#[repr(C)]
pub struct RdpOptions {
    pub host: *const c_char,
    pub port: u16,
    pub username: *const c_char,
    pub domain: *const c_char,
    pub password: *const c_char,
    pub width: u16,
    pub height: u16,
    pub scale_percent: u32,
    pub keyboard_layout: u32,
    pub clipboard: bool,
    pub graphics: u32,
    pub shared_folder: *const c_char,
}

#[repr(C)]
#[derive(Default)]
pub struct RdpStatistics {
    pub received_bytes: u64,
    pub frames: u64,
    pub encoding: u32,
    pub folder: u32,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct RdpCallbacks {
    pub context: *mut c_void,
    pub certificate: extern "C" fn(*mut c_void, *const u8, usize) -> bool,
    pub connected: extern "C" fn(*mut c_void, bool),
    pub desktop_size: extern "C" fn(*mut c_void, u16, u16),
    pub update: extern "C" fn(*mut c_void, *const u32, u16, u16, u16, u16, u16, u16),
    pub present: extern "C" fn(*mut c_void) -> bool,
    pub pointer_image: extern "C" fn(*mut c_void, *const u8, usize, u16, u16, u16, u16),
    pub pointer_visible: extern "C" fn(*mut c_void, bool),
    pub pointer_position: extern "C" fn(*mut c_void, u16, u16),
    pub clipboard_offer: extern "C" fn(*mut c_void, bool),
    pub clipboard_text: extern "C" fn(*mut c_void, *const u8, usize),
    pub closed: extern "C" fn(*mut c_void, i32, *const u8, usize),
}

// SAFETY: volající slibuje, že `context` jde používat z vlákna relace; po předání ho používá jen ono.
unsafe impl Send for RdpCallbacks {}
// SAFETY: sdílí se jen v rámci jediného vlákna relace, knihovna to po zpětných voláních formálně chce.
unsafe impl Sync for RdpCallbacks {}

pub struct RdpSession {
    commands: UnboundedSender<Command>,
    statistics: Arc<Statistics>,
}

/// # Safety
/// `text` je NULL, nebo platný řetězec zakončený nulou.
unsafe fn string(text: *const c_char) -> Option<String> {
    if text.is_null() {
        return None;
    }
    // SAFETY: slib volajícího.
    unsafe { CStr::from_ptr(text) }.to_str().ok().map(str::to_owned)
}

/// # Safety
/// `options` ukazuje na platnou strukturu a volání v `callbacks` platí až do `closed`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_start(options: *const RdpOptions, callbacks: RdpCallbacks) -> *mut RdpSession {
    // SAFETY: slib volajícího.
    let Some(raw) = (unsafe { options.as_ref() }) else { return std::ptr::null_mut() };
    // SAFETY: slib volajícího.
    let (host, username, password, domain) = unsafe { (string(raw.host), string(raw.username), string(raw.password), string(raw.domain)) };
    let (Some(host), Some(username), Some(password)) = (host, username, password) else { return std::ptr::null_mut() };
    // SAFETY: slib volajícího.
    let shared_folder = unsafe { string(raw.shared_folder) };
    if shared_folder.is_none() && !raw.shared_folder.is_null() {
        return std::ptr::null_mut();
    }
    let options = Options {
        host,
        port: raw.port,
        username,
        domain: domain.filter(|domain| !domain.is_empty()),
        password,
        width: raw.width,
        height: raw.height,
        scale_percent: raw.scale_percent,
        keyboard_layout: raw.keyboard_layout,
        clipboard: raw.clipboard,
        graphics: Graphics::new(raw.graphics),
        shared_folder: shared_folder.filter(|path| !path.is_empty()).map(PathBuf::from),
    };
    let (commands, receiver) = unbounded_channel();
    let statistics = Arc::new(Statistics::default());
    let measured = Arc::clone(&statistics);
    let thread = std::thread::Builder::new().name("rdp".into()).stack_size(8 << 20).spawn(move || {
        let callbacks = callbacks;
        session::raise_priority();
        let outcome = catch_unwind(AssertUnwindSafe(|| session::run(options, receiver, callbacks, measured)))
            .unwrap_or_else(|_| Outcome::failed("vnitřní chyba knihovny RDP"));
        (callbacks.closed)(callbacks.context, outcome.reason, outcome.detail.as_ptr(), outcome.detail.len());
    });
    match thread {
        Ok(_) => Box::into_raw(Box::new(RdpSession { commands, statistics })),
        Err(_) => std::ptr::null_mut(),
    }
}

/// # Safety
/// `session` je NULL, nebo ukazatel z `rdp_start`, který se už potom nepoužije.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_close(session: *mut RdpSession) {
    if !session.is_null() {
        // SAFETY: slib volajícího.
        let session = unsafe { Box::from_raw(session) };
        let _ = session.commands.send(Command::Close);
    }
}

/// # Safety
/// `session` je NULL, nebo živý ukazatel z `rdp_start`; `statistics` je NULL, nebo ukazuje na místo pro strukturu.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_statistics(session: *const RdpSession, statistics: *mut RdpStatistics) {
    if statistics.is_null() {
        return;
    }
    // SAFETY: slib volajícího.
    let current = unsafe { session.as_ref() }.map(|session| &session.statistics).map_or_else(RdpStatistics::default, |current| RdpStatistics {
        received_bytes: current.received(),
        frames: current.frames(),
        encoding: current.encoding(),
        folder: current.folder(),
    });
    // SAFETY: slib volajícího.
    unsafe { statistics.write(current) };
}

#[unsafe(no_mangle)]
pub extern "C" fn rdp_h264_available() -> bool {
    catch_unwind(h264::is_available).unwrap_or(false)
}

/// # Safety
/// `session` je NULL, nebo živý ukazatel z `rdp_start`.
unsafe fn send(session: *const RdpSession, command: Command) {
    // SAFETY: slib volajícího.
    if let Some(session) = unsafe { session.as_ref() } {
        let _ = session.commands.send(command);
    }
}

/// # Safety
/// Viz [`send`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_key(session: *const RdpSession, scancode: u8, extended: bool, down: bool) {
    let mut flags = KeyboardFlags::empty();
    flags.set(KeyboardFlags::EXTENDED, extended);
    flags.set(KeyboardFlags::RELEASE, !down);
    // SAFETY: slib volajícího.
    unsafe { send(session, Command::Input(FastPathInputEvent::KeyboardEvent(flags, scancode))) }
}

/// Pause nemá vlastní kód: je to Ctrl a Num Lock s příznakem E1 a hned i puštění (MS-RDPBCGR 2.2.8.1.2.2.1).
///
/// # Safety
/// Viz [`send`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_pause(session: *const RdpSession) {
    for flags in [KeyboardFlags::empty(), KeyboardFlags::RELEASE] {
        for (flags, code) in [(flags | KeyboardFlags::EXTENDED1, 0x1D), (flags, 0x45)] {
            // SAFETY: slib volajícího.
            unsafe { send(session, Command::Input(FastPathInputEvent::KeyboardEvent(flags, code))) }
        }
    }
}

/// # Safety
/// Viz [`send`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_unicode(session: *const RdpSession, unit: u16, down: bool) {
    let flags = if down { KeyboardFlags::empty() } else { KeyboardFlags::RELEASE };
    // SAFETY: slib volajícího.
    unsafe { send(session, Command::Input(FastPathInputEvent::UnicodeKeyboardEvent(flags, unit))) }
}

/// # Safety
/// Viz [`send`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_sync_locks(session: *const RdpSession, scroll: bool, num: bool, caps: bool) {
    let mut flags = SynchronizeFlags::empty();
    flags.set(SynchronizeFlags::SCROLL_LOCK, scroll);
    flags.set(SynchronizeFlags::NUM_LOCK, num);
    flags.set(SynchronizeFlags::CAPS_LOCK, caps);
    // SAFETY: slib volajícího.
    unsafe { send(session, Command::Input(FastPathInputEvent::SyncEvent(flags))) }
}

/// # Safety
/// Viz [`send`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_mouse(session: *const RdpSession, flags: u16, wheel: i16, x: u16, y: u16) {
    let event = MousePdu {
        flags: PointerFlags::from_bits_retain(flags),
        // Mimo tento rozsah by se hodnota při zápisu přetočila.
        number_of_wheel_rotation_units: wheel.clamp(*MousePdu::WHEEL_ROTATION_RANGE.start(), *MousePdu::WHEEL_ROTATION_RANGE.end()),
        x_position: x,
        y_position: y,
    };
    // SAFETY: slib volajícího.
    unsafe { send(session, Command::Input(FastPathInputEvent::MouseEvent(event))) }
}

/// # Safety
/// Viz [`send`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_mouse_extra(session: *const RdpSession, flags: u16, x: u16, y: u16) {
    let event = MouseXPdu { flags: PointerXFlags::from_bits_retain(flags), x_position: x, y_position: y };
    // SAFETY: slib volajícího.
    unsafe { send(session, Command::Input(FastPathInputEvent::MouseEventEx(event))) }
}

/// # Safety
/// Viz [`send`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_resize(session: *const RdpSession, width: u16, height: u16, scale_percent: u32) {
    // SAFETY: slib volajícího.
    unsafe { send(session, Command::Resize { width, height, scale_percent }) }
}

/// # Safety
/// Viz [`send`]; `utf8` ukazuje na `length` platných bajtů.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_offer_clipboard(session: *const RdpSession, utf8: *const u8, length: usize) {
    if utf8.is_null() {
        return;
    }
    // SAFETY: slib volajícího.
    let bytes = unsafe { std::slice::from_raw_parts(utf8, length) };
    // SAFETY: slib volajícího.
    unsafe { send(session, Command::OfferClipboard(String::from_utf8_lossy(bytes).into_owned())) }
}

/// # Safety
/// Viz [`send`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn rdp_request_clipboard(session: *const RdpSession) {
    // SAFETY: slib volajícího.
    unsafe { send(session, Command::RequestClipboard) }
}

#[cfg(test)]
mod tests {
    use std::mem::{offset_of, size_of};

    use super::*;

    /// Stejné rozložení mají struktury v aplikaci pro Windows (RemoteApps.Rdp/Native.cs).
    #[test]
    fn structures_keep_their_layout() {
        assert_eq!((offset_of!(RdpOptions, clipboard), offset_of!(RdpOptions, graphics), offset_of!(RdpOptions, shared_folder)), (52, 56, 64));
        assert_eq!(size_of::<RdpOptions>(), 72);
        assert_eq!((offset_of!(RdpStatistics, frames), offset_of!(RdpStatistics, encoding), offset_of!(RdpStatistics, folder)), (8, 16, 20));
        assert_eq!(size_of::<RdpStatistics>(), 24);
    }

    #[test]
    fn statistics_without_a_session_are_zero() {
        let mut statistics = RdpStatistics { received_bytes: 1, frames: 1, encoding: 1, folder: 1 };
        // SAFETY: NULL místo relace je dovolený a struktura platná.
        unsafe { rdp_statistics(std::ptr::null(), &mut statistics) };
        assert_eq!((statistics.received_bytes, statistics.frames, statistics.encoding, statistics.folder), (0, 0, 0, 0));
    }
}
