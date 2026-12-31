//! Zkušební server RDP nad IronRDP pro testy aplikace. Umí to, co stínový server FreeRDP ne: schránku, znaky Unicode,
//! zámky klávesnice a změnu velikosti plochy.
//!
//! Použití: `rdp-test-server PORT CERT.pem KLÍČ.pem`, heslo účtu `tester` je v RDP_TEST_PASSWORD. Všechno, co server
//! dostane, píše po řádcích na standardní výstup. Text schránky, který klient nabídne, si hned stáhne a podle něj:
//!
//! - `vrat TEXT` nabídne TEXT zpátky,
//! - `tajne TEXT` ho nabídne označený jako od správce hesel,
//! - `hodne POČET` nabídne tolik znaků,
//! - `mlc` nabídne text, ale na žádost o něj neodpoví.

use std::num::{NonZeroU16, NonZeroUsize};
use std::path::Path;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use ironrdp_cliprdr::backend::{ClipboardMessage, CliprdrBackend, CliprdrBackendFactory};
use ironrdp_cliprdr::pdu::{
    ClipboardFormat, ClipboardFormatId, ClipboardFormatName, ClipboardGeneralCapabilityFlags, FileContentsRequest, FileContentsResponse,
    FormatDataRequest, FormatDataResponse, LockDataId,
};
use ironrdp_core::impl_as_any;
use ironrdp_displaycontrol::pdu::DisplayControlMonitorLayout;
use ironrdp_server::{
    BitmapUpdate, CliprdrServerFactory, Credentials, DesktopSize, DisplayContext, DisplayUpdate, KeyboardEvent, MouseEvent, PixelFormat, RdpServer,
    RdpServerDisplay, RdpServerDisplayUpdates, RdpServerInputHandler, ServerEvent, ServerEventSender, ServerResult, TlsIdentityCtx,
};
use tokio::sync::{mpsc::UnboundedSender, watch};

struct Input;

/// Rozšíření klávesy: `e` pro E0, `1` pro E1.
fn suffix(extended: bool, extended1: bool) -> &'static str {
    match (extended, extended1) {
        (true, _) => "e",
        (_, true) => "1",
        _ => "",
    }
}

impl RdpServerInputHandler for Input {
    fn keyboard(&mut self, event: KeyboardEvent) {
        match event {
            KeyboardEvent::Pressed { code, extended, extended1 } => println!("dolu {code:02x}{}", suffix(extended, extended1)),
            KeyboardEvent::Released { code, extended, extended1 } => println!("nahoru {code:02x}{}", suffix(extended, extended1)),
            KeyboardEvent::UnicodePressed(unit) => println!("znak {unit:04x}"),
            KeyboardEvent::UnicodeReleased(_) => {}
            KeyboardEvent::Synchronize(flags) => println!("zamky {}", flags.bits()),
        }
    }

    fn mouse(&mut self, event: MouseEvent) {
        println!("mys {event:?}");
    }
}

#[derive(Clone)]
struct Display(Arc<watch::Sender<DesktopSize>>);

struct Updates {
    size: watch::Receiver<DesktopSize>,
    is_drawn: bool,
}

/// Levá polovina červená, pravá modrá, takže je na obrazu poznat velikost i pořadí barev.
fn picture(size: DesktopSize) -> Option<DisplayUpdate> {
    let half = usize::from(size.width / 2);
    let row = [[0x20, 0x20, 0xC0, 0xFF].repeat(half), [0xC0, 0x40, 0x20, 0xFF].repeat(usize::from(size.width) - half)].concat();
    Some(DisplayUpdate::Bitmap(BitmapUpdate {
        x: 0,
        y: 0,
        width: NonZeroU16::new(size.width)?,
        height: NonZeroU16::new(size.height)?,
        format: PixelFormat::BgrA32,
        stride: NonZeroUsize::new(row.len())?,
        data: row.repeat(size.height.into()).into(),
    }))
}

#[async_trait::async_trait]
impl RdpServerDisplayUpdates for Updates {
    // Volání se smí kdykoli zahodit, stav se proto mění až po čekání.
    async fn next_update(&mut self) -> ServerResult<Option<DisplayUpdate>> {
        if !self.is_drawn {
            self.is_drawn = true;
            let size = *self.size.borrow();
            return Ok(picture(size));
        }
        if self.size.changed().await.is_err() {
            return Ok(None);
        }
        self.is_drawn = false;
        Ok(Some(DisplayUpdate::Resize(*self.size.borrow_and_update())))
    }
}

#[async_trait::async_trait]
impl RdpServerDisplay for Display {
    async fn size(&mut self) -> DesktopSize {
        *self.0.borrow()
    }

    async fn request_initial_size(&mut self, size: DesktopSize) -> DesktopSize {
        self.0.send_replace(size);
        size
    }

    async fn updates(&mut self, _: DisplayContext) -> ServerResult<Box<dyn RdpServerDisplayUpdates>> {
        let mut size = self.0.subscribe();
        size.mark_unchanged();
        Ok(Box::new(Updates { size, is_drawn: false }))
    }

    fn request_layout(&mut self, layout: DisplayControlMonitorLayout) {
        let Some(monitor) = layout.monitors().first() else { return };
        let (width, height) = monitor.dimensions();
        println!("plocha {width}x{height} {}", monitor.desktop_scale_factor().unwrap_or(0));
        if let (Ok(width), Ok(height)) = (width.try_into(), height.try_into()) {
            self.0.send_replace(DesktopSize { width, height });
        }
    }
}

#[derive(Clone, Default)]
struct Clipboard {
    sender: Option<UnboundedSender<ServerEvent>>,
    text: Arc<Mutex<Option<String>>>,
}

impl std::fmt::Debug for Clipboard {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("Clipboard")
    }
}

impl_as_any!(Clipboard);

impl Clipboard {
    fn send(&self, message: ClipboardMessage) {
        if let Some(sender) = &self.sender {
            let _ = sender.send(ServerEvent::Clipboard(message));
        }
    }

    fn offer(&self, text: Option<&str>, is_confidential: bool) {
        *self.text.lock().unwrap() = text.map(str::to_owned);
        let mut formats = vec![ClipboardFormat::new(ClipboardFormatId::CF_UNICODETEXT)];
        if is_confidential {
            let marker = ClipboardFormatName::new("ExcludeClipboardContentFromMonitorProcessing");
            formats.push(ClipboardFormat::new(ClipboardFormatId::new(0xC123)).with_name(marker));
        }
        self.send(ClipboardMessage::SendInitiateCopy(formats));
    }
}

impl CliprdrBackend for Clipboard {
    fn temporary_directory(&self) -> &str {
        ".cliprdr"
    }

    fn client_capabilities(&self) -> ClipboardGeneralCapabilityFlags {
        ClipboardGeneralCapabilityFlags::empty()
    }

    fn on_ready(&mut self) {}
    fn on_request_format_list(&mut self) {}
    fn on_process_negotiated_capabilities(&mut self, _: ClipboardGeneralCapabilityFlags) {}

    fn on_remote_copy(&mut self, formats: &[ClipboardFormat]) {
        if formats.iter().any(|format| format.id() == ClipboardFormatId::CF_UNICODETEXT) {
            self.send(ClipboardMessage::SendInitiatePaste(ClipboardFormatId::CF_UNICODETEXT));
        }
    }

    fn on_format_data_request(&mut self, _: FormatDataRequest) {
        println!("zadost o schranku");
        let text = self.text.lock().unwrap().clone();
        if let Some(text) = text {
            self.send(ClipboardMessage::SendFormatData(FormatDataResponse::new_unicode_string(&text)));
        }
    }

    fn on_format_data_response(&mut self, response: FormatDataResponse<'_>) {
        let Ok(text) = response.to_unicode_string() else { return };
        let text = text.trim_end_matches('\0');
        println!("schranka {}", text.escape_debug());
        match text.split_once(' ') {
            Some(("vrat", text)) => self.offer(Some(text), false),
            Some(("tajne", text)) => self.offer(Some(text), true),
            Some(("hodne", count)) => self.offer(Some(&"x".repeat(count.parse().unwrap_or(0))), false),
            _ if text == "mlc" => self.offer(None, false),
            _ => {}
        }
    }

    fn on_file_contents_request(&mut self, _: FileContentsRequest) {}
    fn on_file_contents_response(&mut self, _: FileContentsResponse<'_>) {}
    fn on_lock(&mut self, _: LockDataId) {}
    fn on_unlock(&mut self, _: LockDataId) {}
}

impl CliprdrBackendFactory for Clipboard {
    fn build_cliprdr_backend(&self) -> Box<dyn CliprdrBackend> {
        Box::new(self.clone())
    }
}

impl ServerEventSender for Clipboard {
    fn set_sender(&mut self, sender: UnboundedSender<ServerEvent>) {
        self.sender = Some(sender);
    }
}

impl CliprdrServerFactory for Clipboard {}

#[tokio::main(flavor = "current_thread")]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let arguments: Vec<String> = std::env::args().skip(1).collect();
    let [port, certificate, key] = arguments.as_slice() else { return Err("Použití: rdp-test-server PORT CERT.pem KLÍČ.pem".into()) };
    let identity = TlsIdentityCtx::init_from_paths(Path::new(certificate), Path::new(key))?;
    let max = DesktopSize { width: 8192, height: 8192 };
    let mut server = RdpServer::builder()
        .with_addr(([127, 0, 0, 1], port.parse()?))
        .with_hybrid(identity.make_acceptor()?, identity.pub_key.clone())
        .with_input_handler(Input)
        .with_display_handler(Display(Arc::new(watch::Sender::new(DesktopSize { width: 1024, height: 768 }))))
        .with_cliprdr_factory(Some(Box::new(Clipboard::default())))
        .with_honor_client_desktop_size(Some(max))
        .build();
    server.set_credentials(Some(Credentials { username: "tester".into(), password: std::env::var("RDP_TEST_PASSWORD")?, domain: None }));
    // Zapomenutý server neběží věčně.
    tokio::select! {
        result = server.run() => Ok(result?),
        () = tokio::time::sleep(Duration::from_secs(1800)) => Ok(()),
    }
}
