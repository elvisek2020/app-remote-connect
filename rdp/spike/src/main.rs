//! Zkouška RDP: přihlásí se k Windows přes NLA, počká na obraz a uloží ho do PNG.
//!
//! Heslo se čte skrytě z terminálu. Neznámý certifikát musí schválit uživatel, změněný spojení zastaví;
//! v obou případech dřív, než serveru odejde cokoli z přihlášení.

mod pins;

use std::io::{self, Write as _};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use anyhow::{Context as _, bail};
use ironrdp_client::config::{ConfigBuilder, Destination};
use ironrdp_client::output_channel::output_channel;
use ironrdp_client::rdp::{RdpClient, RdpInputEvent, RdpOutputEvent};
use ironrdp_pdu::rdp::capability_sets::MajorPlatformType;

use pins::{Pins, Verdict, fingerprint};

const HELP: &str = "\
Použití: rdp-spike --host ADRESA --user JMÉNO [volby]

  --port ČÍSLO       výchozí 3389
  --domain DOMÉNA    jen pro doménové účty
  --size ŠxV         velikost plochy, výchozí 1600x1000
  --resize ŠxV       po připojení zkusí změnit rozlišení
  --out SOUBOR       kam uložit snímek, výchozí snimek.png
  --pins SOUBOR      zapamatované certifikáty, výchozí certifikaty.txt

Na heslo se program zeptá. Podrobný výpis zapne RUST_LOG=info.";

/// Jak dlouho po posledním požadavku sbírat obraz, než se uloží.
const SETTLE: Duration = Duration::from_secs(4);
const CONNECT_TIMEOUT: Duration = Duration::from_secs(30);

struct Options {
    host: String,
    port: u16,
    user: String,
    domain: Option<String>,
    size: (u16, u16),
    resize: Option<(u16, u16)>,
    out: PathBuf,
    pins: PathBuf,
}

fn parse_size(text: &str) -> anyhow::Result<(u16, u16)> {
    let (width, height) = text.split_once('x').context("velikost má tvar 1600x1000")?;
    let size = (width.parse()?, height.parse()?);
    if size.0 < 200 || size.1 < 200 || size.0 > 8192 || size.1 > 8192 {
        bail!("velikost musí být mezi 200 a 8192 body");
    }
    Ok(size)
}

fn parse_options(mut args: impl Iterator<Item = String>) -> anyhow::Result<Options> {
    let (mut host, mut user) = (None, None);
    let mut options = Options {
        host: String::new(),
        port: 3389,
        user: String::new(),
        domain: None,
        size: (1600, 1000),
        resize: None,
        out: "snimek.png".into(),
        pins: "certifikaty.txt".into(),
    };
    while let Some(name) = args.next() {
        let mut value = || args.next().with_context(|| format!("za {name} chybí hodnota"));
        match name.as_str() {
            "--host" => host = Some(value()?),
            "--user" => user = Some(value()?),
            "--port" => options.port = value()?.parse().context("neplatný port")?,
            "--domain" => options.domain = Some(value()?),
            "--size" => options.size = parse_size(&value()?)?,
            "--resize" => options.resize = Some(parse_size(&value()?)?),
            "--out" => options.out = value()?.into(),
            "--pins" => options.pins = value()?.into(),
            _ => bail!("neznámá volba {name}"),
        }
    }
    options.host = host.context("chybí --host")?;
    options.user = user.context("chybí --user")?;
    Ok(options)
}

/// Poslední známý obraz plochy, 0x00RRGGBB.
#[derive(Default)]
struct Screen {
    width: usize,
    height: usize,
    pixels: Vec<u32>,
}

impl Screen {
    fn apply(&mut self, update: ironrdp_client::rdp::DesktopUpdate) {
        let (buffer, width, height, region) = update.into_parts();
        let (width, height) = (usize::from(width.get()), usize::from(height.get()));
        if (width, height) != (self.width, self.height) {
            *self = Self { width, height, pixels: vec![0; width * height] };
        }
        let (left, top) = (usize::from(region.left), usize::from(region.top));
        let columns = usize::from(region.right) - left + 1;
        for (row, line) in buffer.chunks_exact(columns).enumerate() {
            let start = (top + row) * width + left;
            self.pixels[start..start + columns].copy_from_slice(line);
        }
    }

    fn save(&self, file: &PathBuf) -> anyhow::Result<()> {
        let bytes = self.pixels.iter().flat_map(|pixel| {
            let [_, red, green, blue] = pixel.to_be_bytes();
            [red, green, blue]
        });
        image::RgbImage::from_raw(self.width.try_into()?, self.height.try_into()?, bytes.collect())
            .context("obraz nemá očekávanou velikost")?
            .save(file)?;
        Ok(())
    }
}

/// Certifikát, který spojení zastavil.
type Refused = Arc<Mutex<Option<(String, Verdict)>>>;

async fn connect(options: &Options, password: &str, pins: &Pins, refused: &Refused) -> anyhow::Result<()> {
    let server = format!("{}:{}", options.host, options.port);
    let known = pins.clone();
    let mut builder = ConfigBuilder::new()
        .with_destination(Destination::new(server.clone())?)
        .with_username(options.user.clone())
        .with_password(password)
        .with_client_name("RemoteApps")
        .with_client_build(0)
        // Některé servery podle této cesty poznávají běžného klienta; stejnou posílají i ukázky IronRDP.
        .with_client_dir("C:\\Windows\\System32\\mstscax.dll")
        .with_platform(if cfg!(target_os = "ios") { MajorPlatformType::IOS } else { MajorPlatformType::MACINTOSH })
        .with_desktop_width(options.size.0)
        .with_desktop_height(options.size.1)
        .with_connection_timeout(CONNECT_TIMEOUT)
        // Jen NLA: heslo jde až po ověření certifikátu a nikdy do přihlašovací obrazovky serveru.
        .with_credssp(true)
        .with_tls(false)
        .with_certificate_validation_callback({
            let (server, refused) = (server.clone(), Arc::clone(refused));
            Arc::new(move |der, _, _| {
                let print = fingerprint(der);
                let verdict = known.check(&server, &print);
                let accepted = verdict == Verdict::Known;
                if !accepted {
                    *refused.lock().unwrap() = Some((print, verdict));
                }
                accepted
            })
        });
    if let Some(domain) = &options.domain {
        builder = builder.with_domain(domain.clone());
    }

    let (sender, mut events) = output_channel(64);
    let client = RdpClient::new(builder.build()?, sender).with_desktop_updates();
    let input = client.input_sender();
    let started = Instant::now();
    let run = client.run();
    tokio::pin!(run);

    let mut screen = Screen::default();
    let mut updates = 0_u32;
    let mut resize = options.resize;
    let mut deadline = tokio::time::Instant::now() + CONNECT_TIMEOUT + Duration::from_secs(5);
    let mut is_running = true;
    loop {
        let event = tokio::select! {
            biased;
            event = events.recv() => event,
            () = &mut run, if is_running => { is_running = false; continue }
            () = tokio::time::sleep_until(deadline) => {
                if updates == 0 { bail!("server neposlal žádný obraz") }
                if let Some((width, height)) = resize.take() {
                    println!("Měním rozlišení na {width}×{height}");
                    input.try_send(RdpInputEvent::Resize { width, height, scale_factor: 100, physical_size: None }).ok().context("změnu nešlo odeslat")?;
                    deadline = tokio::time::Instant::now() + SETTLE;
                    continue;
                }
                break;
            }
        };
        let seconds = started.elapsed().as_secs_f32();
        match event {
            None => bail!("spojení skončilo dřív, než přišel obraz"),
            Some(RdpOutputEvent::Authentication { kerberos, .. }) => {
                println!("{seconds:.2} s  přihlášeno přes NLA ({})", if kerberos { "Kerberos" } else { "NTLM" });
            }
            Some(RdpOutputEvent::Connected) => println!("{seconds:.2} s  relace navázána"),
            Some(RdpOutputEvent::DesktopSize(size)) => println!("{seconds:.2} s  plocha {}×{}", size.width, size.height),
            Some(RdpOutputEvent::LoginComplete) => println!("{seconds:.2} s  Windows dokončily přihlášení"),
            Some(RdpOutputEvent::LogonError(info)) => println!("{seconds:.2} s  hlášení o přihlášení: {info:?}"),
            Some(RdpOutputEvent::DisplayResizeFallback(reason)) => println!("{seconds:.2} s  rozlišení jen novým připojením: {reason:?}"),
            Some(RdpOutputEvent::DesktopUpdate(update)) => {
                if updates == 0 {
                    println!("{seconds:.2} s  první obraz");
                    deadline = tokio::time::Instant::now() + SETTLE;
                }
                updates += 1;
                screen.apply(update);
            }
            Some(RdpOutputEvent::ConnectionFailure(error)) => return Err(anyhow::Error::new(error).context("připojení se nezdařilo")),
            Some(RdpOutputEvent::Terminated(result)) => bail!("server relaci ukončil: {result:?}"),
            Some(_) => {}
        }
    }
    input.request_graceful_close();
    let _ = tokio::time::timeout(Duration::from_secs(2), async { if is_running { run.await } }).await;

    screen.save(&options.out)?;
    println!("Hotovo: {updates} změn obrazu, poslední plocha {}×{} je v {}", screen.width, screen.height, options.out.display());
    Ok(())
}

fn ask(question: &str) -> io::Result<bool> {
    print!("{question} [ano/ne] ");
    io::stdout().flush()?;
    let mut answer = String::new();
    io::stdin().read_line(&mut answer)?;
    Ok(answer.trim().eq_ignore_ascii_case("ano"))
}

#[tokio::main(flavor = "current_thread")]
async fn main() -> anyhow::Result<()> {
    if std::env::args().any(|argument| argument == "--help" || argument == "-h") {
        println!("{HELP}");
        return Ok(());
    }
    tracing_subscriber::fmt().with_env_filter(tracing_subscriber::EnvFilter::from_default_env()).init();
    let options = parse_options(std::env::args().skip(1)).context(HELP)?;
    let mut pins = Pins::load(options.pins.clone())?;
    let password = match std::env::var("RDP_SPIKE_PASSWORD") {
        Ok(password) => password,
        Err(_) => rpassword::prompt_password(format!("Heslo pro {}: ", options.user))?,
    };

    let refused = Refused::default();
    let mut result = connect(&options, &password, &pins, &refused).await;
    let stopped = refused.lock().unwrap().take();
    match stopped {
        Some((print, Verdict::Unknown)) => {
            println!("K tomuto počítači se připojuješ poprvé. Otisk jeho certifikátu:\n{print}");
            if !ask("Souhlasí a chceš mu důvěřovat?")? {
                bail!("certifikát nebyl schválen, heslo se neodeslalo");
            }
            pins.remember(&format!("{}:{}", options.host, options.port), &print)?;
            result = connect(&options, &password, &pins, &refused).await;
        }
        Some((print, Verdict::Changed { previous })) => {
            bail!("certifikát se změnil, spojení je zablokované a heslo se neodeslalo\n  dřív:  {previous}\n  teď:   {print}")
        }
        _ => {}
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    fn parse(text: &str) -> anyhow::Result<Options> {
        parse_options(text.split(' ').map(str::to_owned))
    }

    #[test]
    fn options() {
        let options = parse("--host pc --user jana --size 800x600").unwrap();
        assert_eq!((options.port, options.size, options.resize), (3389, (800, 600), None));
        for wrong in ["--host pc", "--host pc --user jana --size 1", "--host pc --user jana --password x", "--host"] {
            assert!(parse(wrong).is_err(), "{wrong}");
        }
    }
}
