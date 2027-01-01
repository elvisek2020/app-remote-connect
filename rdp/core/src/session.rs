//! Smyčka jedné relace: události z IronRDP ven, vstup dovnitř.

use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use ironrdp_client::config::{ClipboardType, ConfigBuilder, Destination};
use ironrdp_client::output_channel::output_channel;
use ironrdp_client::rdp::{RdpClient, RdpInputEvent, RdpOutputEvent};
use ironrdp_cliprdr::backend::ClipboardMessage;
use ironrdp_cliprdr::pdu::ClipboardFormatId;
use ironrdp_pdu::input::fast_path::FastPathInputEvent;
use ironrdp_pdu::rdp::capability_sets::MajorPlatformType;
use ironrdp_tls::CertificateValidationCallback;
use tokio::sync::mpsc::UnboundedReceiver;
use tokio::time::{Instant, sleep_until};

use crate::clipboard::{self, LocalText};
use crate::disk;
use crate::h264::{self, Graphics};
use crate::outcome::{self, Outcome};
use crate::queue::InputQueue;
use crate::statistics::{Broken, Statistics};
use crate::RdpCallbacks;

/// Celé připojení včetně přihlášení.
const CONNECT_TIMEOUT: Duration = Duration::from_secs(40);
/// Jak dlouho čekat na rozloučení se serverem, než se spojení zavře natvrdo.
const CLOSE_TIMEOUT: Duration = Duration::from_millis(1500);
/// Nejkratší doba mezi dvěma snímky pro obrazovku.
const FRAME: Duration = Duration::from_millis(16);
const RETRY: Duration = Duration::from_millis(3);
/// Jak často se ptát, jestli dekodér H.264 ještě funguje. Rozbitý dekodér sám žádnou událost nepošle.
const DECODER_CHECK: Duration = Duration::from_secs(1);

pub struct Options {
    pub host: String,
    pub port: u16,
    pub username: String,
    pub domain: Option<String>,
    pub password: String,
    pub width: u16,
    pub height: u16,
    pub scale_percent: u32,
    pub keyboard_layout: u32,
    pub clipboard: bool,
    pub graphics: Graphics,
    pub shared_folder: Option<PathBuf>,
}

pub enum Command {
    Input(FastPathInputEvent),
    Resize { width: u16, height: u16, scale_percent: u32 },
    OfferClipboard(String),
    RequestClipboard,
    Close,
}

/// Relace kreslí a přijímá vstup, nesmí čekat za úlohami na pozadí. Windows dávají novému vláknu běžnou prioritu.
pub fn raise_priority() {
    #[cfg(target_vendor = "apple")]
    {
        unsafe extern "C" {
            fn pthread_set_qos_class_self_np(class: u32, relative: i32) -> i32;
        }
        const USER_INITIATED: u32 = 0x19;
        // SAFETY: systémové volání, které mění jen prioritu tohoto vlákna.
        unsafe { pthread_set_qos_class_self_np(USER_INITIATED, 0) };
    }
}

pub fn run(options: Options, commands: UnboundedReceiver<Command>, callbacks: RdpCallbacks, statistics: Arc<Statistics>) -> Outcome {
    ironrdp_tls::count_received(Arc::clone(&statistics.received));
    match tokio::runtime::Builder::new_current_thread().enable_all().build() {
        Ok(runtime) => runtime.block_on(drive(options, commands, callbacks, statistics)),
        Err(error) => Outcome::failed(error.to_string()),
    }
}

async fn drive(mut options: Options, mut commands: UnboundedReceiver<Command>, callbacks: RdpCallbacks, statistics: Arc<Statistics>) -> Outcome {
    let refused = Arc::new(AtomicBool::new(false));
    let has_clipboard = options.clipboard;
    let uses_h264 = options.graphics == Graphics::H264;
    let shared_folder = options.shared_folder.take();
    let mut sent_size = (options.width, options.height, options.scale_percent);
    let config = match configure(options, callbacks, Arc::clone(&refused), shared_folder.is_some(), &statistics) {
        Ok(config) => config,
        Err(error) => return Outcome::failed(format!("{error:#}")),
    };
    let destination = config.destination().to_string();
    let server_error = Arc::new(Mutex::new(String::new()));
    let (sender, mut events) = output_channel(64);
    let mut client = RdpClient::new(config, sender).with_desktop_updates().with_server_error_info_handler({
        let server_error = Arc::clone(&server_error);
        Box::new(move |info| {
            if let Ok(mut text) = server_error.lock() {
                *text = info.description();
            }
        })
    });
    let input = client.input_sender();
    let local = LocalText::default();
    if has_clipboard {
        client = client.with_cliprdr_backend_factory(Box::new(clipboard::Factory { input: input.clone(), local: Arc::clone(&local), callbacks }));
    }
    if let Some(directory) = shared_folder {
        client = client.with_rdpdr_backend_factory(Box::new(disk::Factory { directory, statistics: Arc::clone(&statistics) }));
    }
    let run = client.run();
    tokio::pin!(run);

    let context = callbacks.context;
    let mut queue = InputQueue::default();
    let mut resize = None;
    let mut is_running = true;
    let mut is_connected = false;
    let mut closing: Option<Instant> = None;
    let mut uses_kerberos = false;
    let mut is_dirty = false;
    let mut next_frame = Instant::now();
    let connect_deadline = Instant::now() + CONNECT_TIMEOUT;

    loop {
        let now = Instant::now();
        if is_connected && closing.is_none() {
            // Na žádost o stejnou velikost server neodpoví a knihovna by po chvíli relaci shodila.
            if resize == Some(sent_size) {
                resize = None;
            }
            if let Some((width, height, scale_factor)) = resize {
                if input.try_send(RdpInputEvent::Resize { width, height, scale_factor, physical_size: None }).is_ok() {
                    sent_size = (width, height, scale_factor);
                    resize = None;
                }
            }
            queue.flush(&input);
        }
        if is_dirty && now >= next_frame {
            is_dirty = !(callbacks.present)(context);
            if !is_dirty {
                statistics.presented();
            }
            next_frame = now + if is_dirty { RETRY } else { FRAME };
        }
        if closing.is_some_and(|deadline| now >= deadline) {
            return Outcome::new(outcome::CLOSED_LOCALLY, "");
        }
        if !is_connected && now >= connect_deadline {
            return Outcome::new(outcome::TIMED_OUT, "");
        }
        if uses_h264 && closing.is_none() {
            match statistics.broken_decoder(now.into_std()) {
                // Aplikace se připojí znovu a obraz začne od začátku.
                Some(Broken::Lost) => return Outcome::new(outcome::CONNECTION_LOST, "dekodér H.264 přestal dávat obraz"),
                Some(Broken::Unusable) => return Outcome::failed("obraz v H.264 tady nejde rozbalit, vyber jiný obraz vzdálené plochy"),
                None => {}
            }
        }
        let wake = [
            (!is_connected).then_some(connect_deadline),
            closing,
            is_dirty.then_some(next_frame),
            (uses_h264 && is_connected).then(|| now + DECODER_CHECK),
            (is_connected && (!queue.is_empty() || resize.is_some())).then(|| now + RETRY),
        ];
        let wake = wake.into_iter().flatten().min().unwrap_or(now + Duration::from_secs(3600));

        let event = tokio::select! {
            command = commands.recv(), if closing.is_none() => {
                match command {
                    Some(Command::Input(event)) => queue.push(event),
                    Some(Command::Resize { width, height, scale_percent }) => resize = Some((width, height, scale_percent)),
                    Some(Command::OfferClipboard(text)) => {
                        if let Ok(mut local) = local.lock() { *local = Some(text) }
                        if has_clipboard { let _ = input.send_clipboard(ClipboardMessage::SendInitiateCopy(clipboard::formats(&local))); }
                    }
                    Some(Command::RequestClipboard) => {
                        let _ = input.send_clipboard(ClipboardMessage::SendInitiatePaste(ClipboardFormatId::CF_UNICODETEXT));
                    }
                    Some(Command::Close) | None => {
                        // Poslední uvolněné klávesy musí odejít dřív než rozloučení.
                        // Rozloučení proto jde stejnou frontou; zvláštní signál je může předběhnout.
                        if is_connected {
                            queue.flush(&input);
                            if !queue.is_empty() || input.try_send(RdpInputEvent::Close).is_err() { input.request_graceful_close() }
                        } else {
                            input.request_close();
                        }
                        closing = Some(now + CLOSE_TIMEOUT);
                    }
                }
                continue;
            }
            event = events.recv() => event,
            () = &mut run, if is_running => { is_running = false; continue }
            () = sleep_until(wake) => continue,
        };

        match event {
            Some(RdpOutputEvent::Authentication { kerberos, .. }) => uses_kerberos = kerberos,
            Some(RdpOutputEvent::Connected) => {
                is_connected = true;
                (callbacks.connected)(context, uses_kerberos);
            }
            Some(RdpOutputEvent::DesktopSize(size)) => (callbacks.desktop_size)(context, size.width, size.height),
            Some(RdpOutputEvent::DesktopUpdate(update)) => {
                let region = update.region();
                (callbacks.update)(
                    context, update.buffer().as_ptr(), update.width().get(), update.height().get(),
                    region.left, region.top, region.right - region.left + 1, region.bottom - region.top + 1,
                );
                statistics.updated();
                is_dirty = true;
            }
            Some(RdpOutputEvent::PointerDefault) => {
                (callbacks.pointer_image)(context, std::ptr::null(), 0, 0, 0, 0, 0);
                (callbacks.pointer_visible)(context, true);
            }
            Some(RdpOutputEvent::PointerHidden) => (callbacks.pointer_visible)(context, false),
            Some(RdpOutputEvent::PointerPosition { x, y }) => (callbacks.pointer_position)(context, x, y),
            Some(RdpOutputEvent::PointerBitmap(pointer)) if pointer.width == 0 || pointer.height == 0 => (callbacks.pointer_visible)(context, false),
            Some(RdpOutputEvent::PointerBitmap(pointer)) => {
                (callbacks.pointer_image)(
                    context, pointer.bitmap_data.as_ptr(), pointer.bitmap_data.len(),
                    pointer.width, pointer.height, pointer.hotspot_x, pointer.hotspot_y,
                );
                (callbacks.pointer_visible)(context, true);
            }
            Some(RdpOutputEvent::ConnectionFailure(_) | RdpOutputEvent::Terminated(_) | RdpOutputEvent::ServerRedirected { .. }) | None
                if closing.is_some() =>
            {
                return Outcome::new(outcome::CLOSED_LOCALLY, "");
            }
            // Knihovna se k cíli připojuje sama a tahle zpráva ji nezdrží. Před heslem ji zastaví až `only_endpoint`.
            // Přesměrování na tentýž server, jen s číslem relace nebo cookie, pokračuje.
            Some(RdpOutputEvent::ServerRedirected { target }) if !target.eq_ignore_ascii_case(&destination) => return Outcome::redirected(&target),
            Some(RdpOutputEvent::ConnectionFailure(_)) if refused.load(Ordering::Acquire) => return Outcome::new(outcome::CERTIFICATE_REFUSED, ""),
            Some(RdpOutputEvent::ConnectionFailure(error)) => return Outcome::of_connecting(&error),
            Some(RdpOutputEvent::Terminated(Ok(reason))) => {
                let detail = server_error.lock().map(|text| text.clone()).unwrap_or_default();
                return Outcome::new(outcome::CLOSED_BY_SERVER, if detail.is_empty() { reason.description() } else { detail });
            }
            // Knihovna by se připojila znovu sama, bez časového limitu a bez rozlišení chyb. Umí to aplikace.
            Some(RdpOutputEvent::DisplayResizeFallback(_)) => return Outcome::new(outcome::CONNECTION_LOST, ""),
            Some(RdpOutputEvent::Terminated(Err(error))) => return Outcome::of_session(&error),
            None => return Outcome::new(outcome::CONNECTION_LOST, ""),
            Some(_) => {}
        }
    }
}

fn configure(
    options: Options, callbacks: RdpCallbacks, refused: Arc<AtomicBool>, has_folder: bool, statistics: &Arc<Statistics>,
) -> Result<ironrdp_client::config::Config, Box<dyn std::error::Error>> {
    // IPv6 adresa potřebuje závorky, jinak by se poslední část vzala jako port.
    let host = if options.host.contains(':') && !options.host.starts_with('[') { format!("[{}]", options.host) } else { options.host };
    let destination = Destination::new(format!("{host}:{}", options.port))?;
    let certificate: CertificateValidationCallback = Arc::new(move |der, _, _| {
        let callbacks = &callbacks;
        let accepted = (callbacks.certificate)(callbacks.context, der.as_ptr(), der.len());
        refused.store(!accepted, Ordering::Release);
        accepted
    });
    // Heslo, schránka ani složka nesmějí na jiný server, než který zadal uživatel, ani když ho pošle sám server.
    ironrdp_tls::only_endpoint(destination.to_string(), Arc::clone(&certificate));
    let mut builder = ConfigBuilder::new()
        .with_destination(destination)
        .with_username(options.username)
        .with_password(options.password)
        .with_client_name("RemoteApps")
        .with_client_build(0)
        // Některé servery podle této cesty poznávají běžného klienta; stejnou posílají i ukázky IronRDP.
        .with_client_dir("C:\\Windows\\System32\\mstscax.dll")
        .with_platform(match std::env::consts::OS {
            "ios" => MajorPlatformType::IOS,
            "windows" => MajorPlatformType::WINDOWS,
            _ => MajorPlatformType::MACINTOSH,
        })
        .with_keyboard_layout(options.keyboard_layout)
        .with_desktop_width(options.width)
        .with_desktop_height(options.height)
        .with_desktop_scale_factor(options.scale_percent)
        .with_connection_timeout(CONNECT_TIMEOUT)
        // Jen NLA: heslo jde až po ověření certifikátu a nikdy do přihlašovací obrazovky serveru.
        .with_credssp(true)
        .with_tls(false)
        // Ukazatel kreslí aplikace sama, aby sledoval ruku bez zpoždění.
        .with_server_pointer(true)
        .with_pointer_software_rendering(false)
        // Grafický kanál dovolí serveru novější kodeky, klasický obraz je výchozí.
        .with_graphics_pipeline(options.graphics != Graphics::Classic)
        .with_h264_decoder((options.graphics != Graphics::Classic).then(|| h264::factory(options.graphics, Arc::clone(statistics))))
        // Bez vypnutí by knihovna nabízela kanál pro disky a tiskárny i prázdný.
        .with_rdpdr(has_folder)
        .with_ports(false)
        .with_printers(false)
        .with_clipboard(if options.clipboard { ClipboardType::Enable } else { ClipboardType::Disable })
        .with_certificate_validation_callback(certificate);
    if let Some(domain) = options.domain {
        builder = builder.with_domain(domain);
    }
    Ok(builder.build()?)
}

#[cfg(test)]
mod tests {
    use std::io;

    use ironrdp_tls::OtherEndpoint;
    use tokio::io::AsyncReadExt;
    use tokio::net::{TcpListener, TcpStream};

    use super::*;

    /// Zkusí TLS proti serveru, který si jen něco přečte a zavře. Vrátí chybu a kolik bajtů k němu došlo.
    async fn upgrade(address: &str, endpoint: &str) -> (io::Error, usize) {
        let listener = TcpListener::bind((address, 0)).await.unwrap();
        let stream = TcpStream::connect(listener.local_addr().unwrap()).await.unwrap();
        let (mut server, _) = listener.accept().await.unwrap();
        let read = async move { server.read(&mut [0; 4096]).await.unwrap() };
        let tls = ironrdp_tls::upgrade_with_certificate_validation_callback_for_endpoint(stream, "server.test", endpoint, Arc::new(|_, _, _| true));
        let (result, received) = tokio::join!(tls, read);
        (result.err().unwrap(), received)
    }

    #[test]
    fn a_redirection_reaches_only_the_server_the_user_entered() {
        let is_other = |error: &io::Error| error.get_ref().is_some_and(|inner| inner.is::<OtherEndpoint>());
        tokio::runtime::Builder::new_current_thread().enable_all().build().unwrap().block_on(async {
            ironrdp_tls::only_endpoint("127.0.0.1:3389".into(), Arc::new(|_, _, _| true));
            // Podruhé je to totéž co přesměrování bez adresy.
            for _ in 0..2 {
                let (error, received) = upgrade("127.0.0.1", "127.0.0.1:3389").await;
                assert!(!is_other(&error) && received > 0, "{error}");
            }
            // Jiné jméno, a stejné jméno s jinou adresou.
            for (address, endpoint) in [("127.0.0.1", "jiny.test:3389"), ("::1", "127.0.0.1:3389")] {
                let (error, received) = upgrade(address, endpoint).await;
                assert!(is_other(&error) && received == 0, "{endpoint}: {error}");
            }
        });
    }
}
