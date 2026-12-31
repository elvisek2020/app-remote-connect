//! RDP pro aplikaci RemoteApps: relace IronRDP za malým rozhraním v C (`include/remote_rdp.h`).
//!
//! Každá relace běží na vlastním vlákně. Vstup jde přes neomezenou frontu, takže se neztratí uvolnění
//! klávesy ani tlačítka, i když je knihovna zrovna zahlcená. Pád uvnitř relace ji ukončí s chybou,
//! nepřenese se do aplikace.

mod clipboard;
mod outcome;
mod queue;
mod session;

use std::ffi::{CStr, c_char, c_void};
use std::panic::{AssertUnwindSafe, catch_unwind};

use ironrdp_pdu::input::fast_path::{FastPathInputEvent, KeyboardFlags, SynchronizeFlags};
use ironrdp_pdu::input::mouse::PointerFlags;
use ironrdp_pdu::input::mouse_x::PointerXFlags;
use ironrdp_pdu::input::{MousePdu, MouseXPdu};
use tokio::sync::mpsc::{UnboundedSender, unbounded_channel};

use outcome::Outcome;
use session::{Command, Options};

#[repr(C)]
pub struct RdpOptions {
    host: *const c_char,
    port: u16,
    username: *const c_char,
    domain: *const c_char,
    password: *const c_char,
    width: u16,
    height: u16,
    scale_percent: u32,
    keyboard_layout: u32,
    clipboard: bool,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct RdpCallbacks {
    context: *mut c_void,
    certificate: extern "C" fn(*mut c_void, *const u8, usize) -> bool,
    connected: extern "C" fn(*mut c_void, bool),
    desktop_size: extern "C" fn(*mut c_void, u16, u16),
    update: extern "C" fn(*mut c_void, *const u32, u16, u16, u16, u16, u16, u16),
    present: extern "C" fn(*mut c_void) -> bool,
    pointer_image: extern "C" fn(*mut c_void, *const u8, usize, u16, u16, u16, u16),
    pointer_visible: extern "C" fn(*mut c_void, bool),
    pointer_position: extern "C" fn(*mut c_void, u16, u16),
    clipboard_offer: extern "C" fn(*mut c_void, bool),
    clipboard_text: extern "C" fn(*mut c_void, *const u8, usize),
    closed: extern "C" fn(*mut c_void, i32, *const u8, usize),
}

// SAFETY: volající slibuje, že `context` jde používat z vlákna relace; po předání ho používá jen ono.
unsafe impl Send for RdpCallbacks {}
// SAFETY: sdílí se jen v rámci jediného vlákna relace, knihovna to po zpětných voláních formálně chce.
unsafe impl Sync for RdpCallbacks {}

pub struct RdpSession {
    commands: UnboundedSender<Command>,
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
    };
    let (commands, receiver) = unbounded_channel();
    let thread = std::thread::Builder::new().name("rdp".into()).stack_size(8 << 20).spawn(move || {
        let callbacks = callbacks;
        session::raise_priority();
        let outcome = catch_unwind(AssertUnwindSafe(|| session::run(options, receiver, callbacks)))
            .unwrap_or_else(|_| Outcome::failed("vnitřní chyba knihovny RDP"));
        (callbacks.closed)(callbacks.context, outcome.reason, outcome.detail.as_ptr(), outcome.detail.len());
    });
    match thread {
        Ok(_) => Box::into_raw(Box::new(RdpSession { commands })),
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
