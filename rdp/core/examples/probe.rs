//! Zkouška celé knihovny přes její rozhraní v C, pro skripty v testing/rdp. Připojí se ke zkušebnímu serveru na tomhle
//! počítači, počká na obraz a vypíše, čím přišel:
//!
//! `probe PORT [--host 127.0.0.1|::1] [--graphics 0|1|2] [--folder CESTA] [--resize ŠÍŘKAxVÝŠKA] [--clipboard TEXT] [--seconds N] [x,y=rrggbb ...]`
//!
//! Text schránky nabídne serveru po prvním obrazu. Skončí v pořádku, jakmile sedí všechny barvy a uběhne zadaný čas, nejdřív ale po prvním obrazu. Přihlašuje se jako
//! `tester` s heslem z RDP_TEST_PASSWORD. Certifikát neověřuje, proto jiný počítač než tenhle zadat nejde.

use std::error::Error;
use std::ffi::{CString, c_void};
use std::ptr::null;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use remote_rdp::{RdpCallbacks, RdpOptions, RdpStatistics, rdp_close, rdp_h264_available, rdp_offer_clipboard, rdp_resize, rdp_start, rdp_statistics};

const TIMEOUT: Duration = Duration::from_secs(25);
/// Ztrátová komprese barvy trochu mění.
const TOLERANCE: i32 = 12;

#[derive(Default)]
struct Screen {
    width: usize,
    height: usize,
    pixels: Vec<u32>,
    frames: u32,
    closed: Option<(i32, String)>,
}

fn screen(context: *mut c_void) -> std::sync::MutexGuard<'static, Screen> {
    // SAFETY: je to `Mutex` z `main`, který žije až do konce programu.
    unsafe { &*context.cast::<Mutex<Screen>>() }.lock().expect("obraz")
}

extern "C" fn certificate(_: *mut c_void, _: *const u8, _: usize) -> bool {
    true
}

extern "C" fn desktop_size(context: *mut c_void, width: u16, height: u16) {
    let mut screen = screen(context);
    (screen.width, screen.height) = (width.into(), height.into());
    screen.pixels = vec![0; usize::from(width) * usize::from(height)];
}

extern "C" fn update(context: *mut c_void, pixels: *const u32, width: u16, height: u16, left: u16, top: u16, columns: u16, rows: u16) {
    let mut screen = screen(context);
    if (screen.width, screen.height) != (width.into(), height.into()) {
        (screen.width, screen.height) = (width.into(), height.into());
        screen.pixels = vec![0; usize::from(width) * usize::from(height)];
    }
    let (left, top, columns, rows) = (usize::from(left), usize::from(top), usize::from(columns), usize::from(rows));
    // SAFETY: knihovna předává celý výřez, řádky jsou bez mezer.
    let source = unsafe { std::slice::from_raw_parts(pixels, columns * rows) };
    for (index, row) in source.chunks_exact(columns).enumerate() {
        let start = (top + index) * screen.width + left;
        screen.pixels[start..start + columns].copy_from_slice(row);
    }
}

extern "C" fn present(context: *mut c_void) -> bool {
    screen(context).frames += 1;
    true
}

extern "C" fn closed(context: *mut c_void, reason: i32, detail: *const u8, length: usize) {
    // SAFETY: knihovna předává platný text.
    let detail = unsafe { std::slice::from_raw_parts(detail, length) };
    screen(context).closed = Some((reason, String::from_utf8_lossy(detail).into_owned()));
}

extern "C" fn connected(_: *mut c_void, _: bool) {}
extern "C" fn pointer_image(_: *mut c_void, _: *const u8, _: usize, _: u16, _: u16, _: u16, _: u16) {}
extern "C" fn pointer_visible(_: *mut c_void, _: bool) {}
extern "C" fn pointer_position(_: *mut c_void, _: u16, _: u16) {}
extern "C" fn clipboard_offer(_: *mut c_void, _: bool) {}
extern "C" fn clipboard_text(_: *mut c_void, _: *const u8, _: usize) {}

struct Color {
    x: usize,
    y: usize,
    value: u32,
}

fn is_close(got: u32, want: u32) -> bool {
    got.to_be_bytes().iter().zip(want.to_be_bytes()).skip(1).all(|(got, want)| (i32::from(*got) - i32::from(want)).abs() <= TOLERANCE)
}

fn main() -> Result<(), Box<dyn Error>> {
    let mut arguments = std::env::args().skip(1);
    let port = arguments.next().ok_or("chybí port")?.parse()?;
    let mut host = "127.0.0.1".to_owned();
    let (mut graphics, mut folder, mut resize, mut clipboard, mut seconds, mut colors) = (0, None, None, None, 0, Vec::new());
    while let Some(argument) = arguments.next() {
        let mut value = || arguments.next().ok_or_else(|| format!("chybí hodnota za {argument}"));
        match argument.as_str() {
            "--graphics" => graphics = value()?.parse()?,
            "--folder" => folder = Some(CString::new(value()?)?),
            "--host" => host = value()?,
            "--clipboard" => clipboard = Some(value()?),
            "--seconds" => seconds = value()?.parse()?,
            "--resize" => {
                let value = value()?;
                let (width, height) = value.split_once('x').ok_or("velikost má být ŠÍŘKAxVÝŠKA")?;
                resize = Some((width.parse()?, height.parse()?));
            }
            _ => {
                let (place, value) = argument.split_once('=').ok_or("barva má být x,y=rrggbb")?;
                let (x, y) = place.split_once(',').ok_or("barva má být x,y=rrggbb")?;
                colors.push(Color { x: x.parse()?, y: y.parse()?, value: u32::from_str_radix(value, 16)? });
            }
        }
    }
    let screen: &'static Mutex<Screen> = Box::leak(Box::default());
    if !["127.0.0.1", "::1"].contains(&host.as_str()) {
        return Err("připojit se jde jen k tomuhle počítači".into());
    }
    let (host, username) = (CString::new(host)?, CString::new("tester")?);
    let password = CString::new(std::env::var("RDP_TEST_PASSWORD")?)?;
    let options = RdpOptions {
        host: host.as_ptr(), port, username: username.as_ptr(), domain: null(), password: password.as_ptr(),
        width: 1600, height: 1000, scale_percent: 100, keyboard_layout: 0x0405, clipboard: clipboard.is_some(),
        graphics, shared_folder: folder.as_ref().map_or(null(), |folder| folder.as_ptr()),
    };
    let callbacks = RdpCallbacks {
        context: std::ptr::from_ref(screen).cast_mut().cast(),
        certificate, connected, desktop_size, update, present, pointer_image, pointer_visible, pointer_position, clipboard_offer, clipboard_text, closed,
    };
    println!("h264 {}", if rdp_h264_available() { "ano" } else { "ne" });
    // SAFETY: texty platí po dobu volání a `screen` napořád.
    let session = unsafe { rdp_start(&options, callbacks) };
    if session.is_null() {
        return Err("neplatné volby".into());
    }

    let started = Instant::now();
    let mut statistics = RdpStatistics::default();
    let mut wrong = Vec::new();
    let is_right = loop {
        std::thread::sleep(Duration::from_millis(50));
        // SAFETY: relace ještě není zavřená.
        unsafe { rdp_statistics(session, &mut statistics) };
        let screen = screen.lock().expect("obraz");
        if let Some((reason, detail)) = &screen.closed {
            println!("konec {reason} {detail}");
            break false;
        }
        if screen.frames > 0
            && let Some((width, height)) = resize.take()
        {
            // SAFETY: jako výš.
            unsafe { rdp_resize(session, width, height, 100) };
            continue;
        }
        if screen.frames > 0
            && let Some(text) = clipboard.take()
        {
            // SAFETY: jako výš; text platí po dobu volání.
            unsafe { rdp_offer_clipboard(session, text.as_ptr(), text.len()) };
        }
        wrong = colors
            .iter()
            .map(|color| (color, screen.pixels.get(color.y * screen.width + color.x).copied().unwrap_or(u32::MAX)))
            .filter(|(color, got)| !is_close(*got, color.value))
            .map(|(color, got)| format!("{},{}: {got:06x}, čekám {:06x}", color.x, color.y, color.value))
            .collect();
        if screen.frames > 0 && wrong.is_empty() && started.elapsed() >= Duration::from_secs(seconds) {
            println!("plocha {}x{}", screen.width, screen.height);
            break true;
        }
        if started.elapsed() > TIMEOUT {
            break false;
        }
    };
    println!("snimky {} bajty {} kodovani {} slozka {}", statistics.frames, statistics.received_bytes, statistics.encoding, statistics.folder);
    wrong.iter().for_each(|line| println!("barva {line}"));
    // SAFETY: platná relace, potom se už nepoužije.
    unsafe { rdp_close(session) };
    // Než se soubory ve sdílené složce zavřou.
    std::thread::sleep(Duration::from_millis(500));
    if is_right { Ok(()) } else { Err("nesedí".into()) }
}
