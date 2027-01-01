//! Zkušební server RDP nad IronRDP pro testy aplikace. Umí to, co stínový server FreeRDP ne: schránku, znaky Unicode,
//! zámky klávesnice, změnu velikosti plochy, grafický kanál s H.264 (viz `graphics.rs`) a sdílený disk (viz `disk.rs`).
//!
//! Použití: `rdp-test-server PORT CERT.pem KLÍČ.pem [ADRESA]`, heslo účtu `tester` je v RDP_TEST_PASSWORD. Poslouchá na
//! 127.0.0.1, nebo na zadané adrese. Všechno, co server dostane, píše po řádcích na standardní výstup. Text schránky,
//! který klient nabídne, si hned stáhne a podle něj:
//!
//! - `vrat TEXT` nabídne TEXT zpátky,
//! - `tajne TEXT` ho nabídne označený jako od správce hesel,
//! - `hodne POČET` nabídne tolik znaků,
//! - `mlc` nabídne text, ale na žádost o něj neodpoví,
//! - `presmeruj` pošle klienta znovu na tenhle server (Server Redirection jen s číslem relace a cookie). Po návratu klient
//!   nabídne schránku znovu, každá druhá žádost se proto přejde,
//! - `presmeruj JMÉNO ADRESA` ho pošle jinam a jako certifikát cíle ohlásí ten svůj.

mod disk;
mod graphics;
#[path = "../../../../rdp/core/src/h264/pcm.rs"]
mod pcm;

use std::num::{NonZeroU16, NonZeroUsize};
use std::net::IpAddr;
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use ironrdp_cliprdr::backend::{ClipboardMessage, CliprdrBackend, CliprdrBackendFactory};
use ironrdp_cliprdr::pdu::{
    ClipboardFormat, ClipboardFormatId, ClipboardFormatName, ClipboardGeneralCapabilityFlags, FileContentsRequest, FileContentsResponse,
    FormatDataRequest, FormatDataResponse, LockDataId,
};
use ironrdp_core::impl_as_any;
use ironrdp_displaycontrol::pdu::DisplayControlMonitorLayout;
use ironrdp_pdu::rdp::server_redirection::{ServerRedirectionPdu, TargetCertificateContainer};
use ironrdp_server::{
    BitmapUpdate, CliprdrServerFactory, ConnectionHandler, Credentials, DesktopSize, DisplayContext, DisplayUpdate, GfxServerHandle, KeyboardEvent, MouseEvent, PixelFormat,
    RdpServer, RdpServerDisplay, RdpServerDisplayUpdates, RdpServerInputHandler, ServerEvent, ServerEventSender, ServerResult, TlsIdentityCtx,
};
use tokio::sync::{mpsc::UnboundedSender, watch};

struct Logins;

impl ConnectionHandler for Logins {
    fn on_authenticated(&mut self, success: bool, _: Option<&str>) {
        println!("prihlaseni {}", if success { "ano" } else { "ne" });
    }
}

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

struct Display {
    size: Arc<watch::Sender<DesktopSize>>,
    sender: graphics::Sender,
}

struct Updates {
    size: watch::Receiver<DesktopSize>,
    is_drawn: bool,
    graphics: Option<Graphics>,
}

/// Grafický kanál, který si klient řekl. Otevře ho až po prvním klasickém obrazu.
struct Graphics {
    server: GfxServerHandle,
    sender: UnboundedSender<ServerEvent>,
    is_drawn: bool,
}

impl Graphics {
    fn draw(&mut self, size: DesktopSize) -> bool {
        if let Some(event) = self.server.lock().ok().and_then(|mut server| graphics::draw(&mut server, size)) {
            self.is_drawn = self.sender.send(event).is_ok();
        }
        self.is_drawn
    }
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
        while let Some(graphics) = self.graphics.as_mut().filter(|graphics| !graphics.is_drawn) {
            tokio::time::sleep(Duration::from_millis(20)).await;
            graphics.draw(*self.size.borrow());
        }
        if self.size.changed().await.is_err() {
            return Ok(None);
        }
        let size = *self.size.borrow_and_update();
        if let Some(graphics) = &mut self.graphics {
            graphics.is_drawn = false;
            graphics.draw(size);
            return Ok(Some(DisplayUpdate::GraphicsResize(size)));
        }
        self.is_drawn = false;
        Ok(Some(DisplayUpdate::Resize(size)))
    }
}

#[async_trait::async_trait]
impl RdpServerDisplay for Display {
    async fn size(&mut self) -> DesktopSize {
        *self.size.borrow()
    }

    async fn request_initial_size(&mut self, size: DesktopSize) -> DesktopSize {
        self.size.send_replace(size);
        size
    }

    async fn updates(&mut self, context: DisplayContext) -> ServerResult<Box<dyn RdpServerDisplayUpdates>> {
        let mut size = self.size.subscribe();
        size.mark_unchanged();
        let graphics = context.gfx_handle.zip(self.sender.get().cloned()).map(|(server, sender)| Graphics { server, sender, is_drawn: false });
        Ok(Box::new(Updates { size, is_drawn: false, graphics }))
    }

    fn request_layout(&mut self, layout: DisplayControlMonitorLayout) {
        let Some(monitor) = layout.monitors().first() else { return };
        let (width, height) = monitor.dimensions();
        println!("plocha {width}x{height} {}", monitor.desktop_scale_factor().unwrap_or(0));
        if let (Ok(width), Ok(height)) = (width.try_into(), height.try_into()) {
            self.size.send_replace(DesktopSize { width, height });
        }
    }
}

#[derive(Clone, Default)]
struct Clipboard {
    sender: Option<UnboundedSender<ServerEvent>>,
    text: Arc<Mutex<Option<String>>>,
    certificate: Vec<u8>,
    is_returning: Arc<AtomicBool>,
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

    /// Přesměruje klienta na jméno a adresu, nebo bez nich zpátky sem.
    fn redirect(&self, target: Option<(&str, &str)>) {
        println!("presmerovani {}", target.map_or("sem", |(name, _)| name));
        let redirection = ServerRedirectionPdu {
            session_id: 7,
            load_balance_info: target.is_none().then(|| b"Cookie: msts=3640205228.15629.0000\r\n".to_vec()),
            target_fqdn: target.map(|(name, _)| name.into()),
            target_net_address: target.map(|(_, address)| address.into()),
            target_certificate: target.map(|_| TargetCertificateContainer::from_certificate_der(self.certificate.clone())),
            ..Default::default()
        };
        if let Some(sender) = &self.sender {
            let _ = sender.send(ServerEvent::Redirect(Box::new(redirection)));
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
            Some(("presmeruj", target)) => self.redirect(target.split_once(' ')),
            _ if text == "presmeruj" => {
                if !self.is_returning.fetch_xor(true, Ordering::Relaxed) {
                    self.redirect(None);
                }
            }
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
    let (port, certificate, key, address) = match arguments.as_slice() {
        [port, certificate, key] => (port, certificate, key, "127.0.0.1"),
        [port, certificate, key, address] => (port, certificate, key, address.as_str()),
        _ => return Err("Použití: rdp-test-server PORT CERT.pem KLÍČ.pem [ADRESA]".into()),
    };
    let identity = TlsIdentityCtx::init_from_paths(Path::new(certificate), Path::new(key))?;
    let clipboard = Clipboard { certificate: identity.certs.first().ok_or("chybí certifikát")?.to_vec(), ..Default::default() };
    let max = DesktopSize { width: 8192, height: 8192 };
    let sender = graphics::Sender::default();
    let mut server = RdpServer::builder()
        .with_addr((address.parse::<IpAddr>()?, port.parse()?))
        .with_hybrid(identity.make_acceptor()?, identity.pub_key.clone())
        .with_input_handler(Input)
        .with_display_handler(Display { size: Arc::new(watch::Sender::new(DesktopSize { width: 1024, height: 768 })), sender: Arc::clone(&sender) })
        .with_cliprdr_factory(Some(Box::new(clipboard)))
        .with_gfx_factory(Some(Box::new(graphics::Factory(sender))))
        .with_rdpdr_factory(Some(Box::<disk::Factory>::default()))
        .with_connection_handler(Some(Box::new(Logins)))
        .with_honor_client_desktop_size(Some(max))
        .build();
    server.set_credentials(Some(Credentials { username: "tester".into(), password: std::env::var("RDP_TEST_PASSWORD")?, domain: None }));
    // Zapomenutý server neběží věčně.
    tokio::select! {
        result = server.run() => Ok(result?),
        () = tokio::time::sleep(Duration::from_secs(1800)) => Ok(()),
    }
}
