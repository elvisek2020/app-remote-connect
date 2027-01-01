//! Sdílená složka, kterou vzdálené Windows vidí jako disk. Nic jiného se nenabízí: žádné porty, tiskárny ani karty.
//!
//! Se soubory pracuje ironrdp-rdpdr-native, které ven ze složky nepustí `..`, absolutní cestu ani symbolický odkaz. Tady je
//! jen vlákno, na kterém běží: pomalý disk, síťová složka nebo soubor stahovaný z iCloudu by jinak zastavily obraz i vstup.

use std::collections::VecDeque;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::time::{Duration, Instant};

use ironrdp_core::impl_as_any;
use ironrdp_pdu::{PduResult, pdu_other_err};
use ironrdp_rdpdr::backend::{RdpdrBackend, RdpdrBackendFactory, RdpdrBackendFactoryResult, RdpdrBackendProduct, RdpdrDrive};
use ironrdp_rdpdr::pdu::efs::{
    AnyIoCtlCode, DecodedDeviceControlRequest, DeviceControlRequest, NtStatus, ServerDeviceAnnounceResponse, ServerDriveIoRequest,
};
use ironrdp_rdpdr::pdu::esc::{ScardCall, ScardIoCtlCode};
use ironrdp_svc::SvcMessage;

use crate::statistics::{FOLDER_FAILED, FOLDER_SHARED, Statistics};

/// Jméno disku ve vzdálených Windows.
const NAME: &str = "RemoteApps";
const DEVICE: u32 = 1;
/// Jak dlouho smí odpověď zdržet relaci. Běžný disk odpoví dřív; co nestihne, pošle se, až bude hotové. IronRDP se na
/// hotové odpovědi ptá jen jednou za 50 ms, bez tohohle čekání by tak dlouho trvala každá drobnost.
const PATIENCE: Duration = Duration::from_millis(10);
/// Jak dlouho čekat, jestli složka existuje.
const OPEN_TIMEOUT: Duration = Duration::from_secs(2);
/// Jak dlouho po konci relace čekat na zavření souborů. Potom aplikace přestane mít ke složce přístup.
const CLOSE_TIMEOUT: Duration = Duration::from_millis(200);
/// Jak často se ve Windows ptát na změny ve složce a na uvolněné zámky souborů.
const DEFERRED: Duration = Duration::from_millis(50);
/// Meze proti serveru, který by žádostmi zabral všechnu paměť. Windows jich mají rozdělaných nejvýš desítky.
const MAXIMUM_MESSAGE: usize = 32 << 20;
const MAXIMUM_WAITING: usize = 1024;
const MAXIMUM_WAITING_BYTES: usize = 128 << 20;
/// Víc dat v jedné odpovědi ironrdp-rdpdr-native nepošle, větší žádost odmítne.
const MAXIMUM_REPLY: usize = 1 << 20;

#[cfg(unix)]
fn open(directory: &Path) -> Option<impl RdpdrBackend + use<>> {
    let text = directory.to_str()?.to_owned();
    directory.is_dir().then(|| ironrdp_rdpdr_native::NixRdpdrBackend::new(text))
}

#[cfg(windows)]
fn open(directory: &Path) -> Option<impl RdpdrBackend + use<>> {
    directory.is_dir().then(|| ironrdp_rdpdr_native::WindowsRdpdrBackend::new(DEVICE, directory).ok()).flatten()
}

pub struct Factory {
    pub directory: PathBuf,
    pub statistics: Arc<Statistics>,
}

impl RdpdrBackendFactory for Factory {
    fn build_rdpdr_backend(&self) -> RdpdrBackendFactoryResult<RdpdrBackendProduct> {
        let Some(disk) = Disk::open(&self.directory, Arc::clone(&self.statistics)) else {
            // Kvůli složce na odpojeném disku se připojení nemá zmařit.
            self.statistics.set_folder(FOLDER_FAILED);
            return Ok(RdpdrBackendProduct::new(Box::new(ironrdp_rdpdr::NoopRdpdrBackend), Vec::new()));
        };
        Ok(RdpdrBackendProduct::new(Box::new(disk), vec![RdpdrDrive::new(DEVICE, NAME.to_owned())]))
    }
}

enum Job {
    Request(Box<ServerDriveIoRequest>),
    Control(Box<DecodedDeviceControlRequest<AnyIoCtlCode>>),
    Restore(u32),
    Reset,
}

impl Job {
    /// Kolik paměti žádost drží, než na ni přijde řada, a kolik nejvýš zabere odpověď, než ji relace odešle.
    fn size(&self) -> usize {
        let reply = |length: u32| usize::try_from(length).unwrap_or(usize::MAX).min(MAXIMUM_REPLY);
        match self {
            Self::Request(request) => match request.as_ref() {
                ServerDriveIoRequest::DeviceWriteRequest(write) => write.write_data.len(),
                ServerDriveIoRequest::DeviceReadRequest(read) => reply(read.length),
                _ => 0,
            },
            Self::Control(control) => control.input_buffer.len() + reply(control.request.output_buffer_length),
            Self::Restore(_) | Self::Reset => 0,
        }
    }
}

type Messages = PduResult<Vec<SvcMessage>>;

enum Reply {
    /// Odpověď na žádost, v pořadí žádostí.
    Done(Messages),
    /// Dodatečná odpověď: změna ve složce nebo uvolněný zámek.
    Later(Messages),
}

/// Běží na vlastním vlákně, dokud relace nezmizí.
fn serve(mut backend: impl RdpdrBackend, jobs: &Receiver<Job>, replies: &Sender<Reply>) {
    loop {
        let job = if cfg!(windows) { jobs.recv_timeout(DEFERRED) } else { jobs.recv().map_err(|_| RecvTimeoutError::Disconnected) };
        let reply = match job {
            Ok(Job::Request(request)) => Some(backend.handle_drive_io_request(*request)),
            Ok(Job::Control(request)) => Some(backend.handle_drive_device_control(*request)),
            Ok(Job::Restore(device)) => {
                // Kdyby složka mezitím zmizela, selžou až žádosti o soubory. Relaci kvůli ní končit netřeba.
                let _ = backend.restore_drive(device);
                Some(Ok(Vec::new()))
            }
            Ok(Job::Reset) => Some(backend.reset().map(|()| Vec::new())),
            Err(RecvTimeoutError::Timeout) => None,
            Err(RecvTimeoutError::Disconnected) => return,
        };
        let later = backend.poll_deferred_messages();
        let later = (!matches!(&later, Ok(messages) if messages.is_empty())).then_some(Reply::Later(later));
        if [reply.map(Reply::Done), later].into_iter().flatten().any(|reply| replies.send(reply).is_err()) {
            return;
        }
    }
}

struct Disk {
    /// Prázdné až při zavírání.
    jobs: Option<Sender<Job>>,
    replies: Receiver<Reply>,
    /// Velikosti žádostí, na které ještě nepřišla odpověď.
    waiting: VecDeque<usize>,
    /// Kolik nejstarších z nich patří době před novým začátkem kanálu. Jejich odpovědi už server nečeká.
    stale: usize,
    statistics: Arc<Statistics>,
}

impl std::fmt::Debug for Disk {
    // Bez cesty ke složce, aby se nedostala do výpisů.
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("disk::Disk")
    }
}

impl_as_any!(Disk);

impl Disk {
    fn open(directory: &Path, statistics: Arc<Statistics>) -> Option<Self> {
        if !directory.is_absolute() {
            return None;
        }
        let (jobs, job_receiver) = channel();
        let (reply_sender, replies) = channel();
        let (opened, is_open) = channel();
        let directory = directory.to_owned();
        std::thread::Builder::new()
            .name("rdp-disk".into())
            .spawn(move || {
                let backend = open(&directory);
                let _ = opened.send(backend.is_some());
                if let Some(backend) = backend {
                    serve(backend, &job_receiver, &reply_sender);
                }
            })
            .ok()?;
        is_open.recv_timeout(OPEN_TIMEOUT).unwrap_or(false).then_some(Self { jobs: Some(jobs), replies, waiting: VecDeque::new(), stale: 0, statistics })
    }

    fn submit(&mut self, job: Job) -> Messages {
        let size = job.size();
        if self.waiting.len() >= MAXIMUM_WAITING || self.waiting.iter().sum::<usize>() + size > MAXIMUM_WAITING_BYTES {
            return Err(pdu_other_err!("server poslal víc žádostí o soubory, než jde vyřídit"));
        }
        let was_idle = self.waiting.is_empty();
        if !self.jobs.as_ref().is_some_and(|jobs| jobs.send(job).is_ok()) {
            return Err(Self::stopped());
        }
        self.waiting.push_back(size);
        // Když už se na něco čeká, je disk pomalý a další čekání by relaci zdržovalo pokaždé.
        let patience = if was_idle { PATIENCE } else { Duration::ZERO };
        self.collect(patience)
    }

    /// Hotové odpovědi; když žádná není, počká na první nejvýš `patience`.
    fn collect(&mut self, patience: Duration) -> Messages {
        let mut messages = Vec::new();
        let deadline = Instant::now() + patience;
        while !self.waiting.is_empty() || patience.is_zero() {
            match self.replies.recv_timeout(deadline.saturating_duration_since(Instant::now())) {
                Ok(Reply::Done(reply)) => {
                    self.waiting.pop_front();
                    if self.stale > 0 {
                        self.stale -= 1;
                    } else {
                        messages.extend(reply?);
                    }
                }
                Ok(Reply::Later(reply)) if self.stale == 0 => messages.extend(reply?),
                Ok(Reply::Later(_)) => {}
                Err(RecvTimeoutError::Timeout) => break,
                Err(RecvTimeoutError::Disconnected) => return Err(Self::stopped()),
            }
        }
        Ok(messages)
    }

    fn stopped() -> ironrdp_pdu::PduError {
        pdu_other_err!("sdílená složka přestala pracovat")
    }
}

impl Drop for Disk {
    fn drop(&mut self) {
        // Bez žádostí vlákno skončí a soubory zavře. Na zaseknutý disk se ale čekat nebude.
        self.jobs = None;
        let deadline = Instant::now() + CLOSE_TIMEOUT;
        while self.replies.recv_timeout(deadline.saturating_duration_since(Instant::now())).is_ok() {}
    }
}

impl RdpdrBackend for Disk {
    fn max_filesystem_message_size(&self) -> Option<usize> {
        Some(MAXIMUM_MESSAGE)
    }

    fn supports_drive_security(&self) -> bool {
        // Totéž co ironrdp-rdpdr-native pro daný systém.
        cfg!(windows)
    }

    fn reset(&mut self) -> PduResult<()> {
        self.submit(Job::Reset)?;
        self.stale = self.waiting.len();
        Ok(())
    }

    fn restore_drive(&mut self, device_id: u32) -> PduResult<()> {
        self.submit(Job::Restore(device_id)).map(drop)
    }

    fn remove_drive(&mut self, _: u32) -> Messages {
        // Jediný disk, takže stačí zavřít všechno. Server ho odmítl, na odpovědi tedy nečeká.
        self.reset().map(|()| Vec::new())
    }

    fn handle_server_device_announce_response(&mut self, pdu: ServerDeviceAnnounceResponse) -> PduResult<()> {
        self.statistics.set_folder(if pdu.result_code == NtStatus::SUCCESS { FOLDER_SHARED } else { FOLDER_FAILED });
        Ok(())
    }

    fn handle_scard_call(&mut self, _: DeviceControlRequest<ScardIoCtlCode>, _: ScardCall) -> Messages {
        Ok(Vec::new())
    }

    fn handle_drive_io_request(&mut self, request: ServerDriveIoRequest) -> Messages {
        self.submit(Job::Request(Box::new(request)))
    }

    fn handle_drive_device_control(&mut self, request: DecodedDeviceControlRequest<AnyIoCtlCode>) -> Messages {
        self.submit(Job::Control(Box::new(request)))
    }

    fn poll_deferred_messages(&mut self) -> Messages {
        self.collect(Duration::ZERO)
    }
}

#[cfg(test)]
mod tests {
    use std::fs;
    use std::sync::atomic::{AtomicU32, Ordering};

    use ironrdp_rdpdr::pdu::efs::{
        Boolean, CreateDisposition, CreateOptions, DesiredAccess, DeviceCloseRequest, DeviceCreateRequest, DeviceFlushBuffersRequest, DeviceIoRequest,
        DeviceReadRequest, DeviceWriteRequest, FileAttributes, FileBasicInformation, FileDispositionInformation, FileInformationClass,
        FileInformationClassLevel, FileRenameInformation, MajorFunction, MinorFunction, ServerDriveQueryDirectoryRequest,
        ServerDriveSetInformationRequest, SharedAccess,
    };

    use super::*;

    /// Dočasná složka, vedle které leží soubor, ke kterému se server nesmí dostat.
    struct Folder(PathBuf);

    impl Folder {
        fn new() -> Self {
            static NEXT: AtomicU32 = AtomicU32::new(0);
            let root = std::env::temp_dir().join(format!("remoteapps-disk-{}-{}", std::process::id(), NEXT.fetch_add(1, Ordering::Relaxed)));
            fs::create_dir_all(root.join("sdilena")).unwrap();
            fs::write(root.join("tajne.txt"), "tajné").unwrap();
            Self(root)
        }

        fn shared(&self) -> PathBuf {
            self.0.join("sdilena")
        }

        fn disk(&self) -> Disk {
            let mut disk = Disk::open(&self.shared(), Arc::default()).unwrap();
            disk.reset().unwrap();
            disk.restore_drive(DEVICE).unwrap();
            disk
        }
    }

    impl Drop for Folder {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    fn header(file_id: u32, major_function: MajorFunction) -> DeviceIoRequest {
        DeviceIoRequest { device_id: DEVICE, file_id, completion_id: 7, major_function, minor_function: MinorFunction::from(0) }
    }

    /// Jedna odpověď: stav a to, co je za ním.
    fn ask(disk: &mut Disk, request: ServerDriveIoRequest) -> (NtStatus, Vec<u8>) {
        let mut messages = disk.handle_drive_io_request(request).unwrap();
        let deadline = Instant::now() + Duration::from_secs(5);
        while messages.is_empty() && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(1));
            messages = disk.poll_deferred_messages().unwrap();
        }
        assert_eq!(messages.len(), 1);
        let bytes = messages[0].encode_unframed_pdu().unwrap();
        (NtStatus::from(u32::from_le_bytes(bytes[12..16].try_into().unwrap())), bytes[16..].to_vec())
    }

    fn open_with(disk: &mut Disk, path: &str, desired_access: DesiredAccess, create_disposition: CreateDisposition) -> Result<u32, NtStatus> {
        let (status, rest) = ask(
            disk,
            ServerDriveIoRequest::ServerCreateDriveRequest(DeviceCreateRequest {
                device_io_request: header(0, MajorFunction::Create),
                desired_access,
                allocation_size: 0,
                file_attributes: FileAttributes::empty(),
                shared_access: SharedAccess::FILE_SHARE_READ | SharedAccess::FILE_SHARE_WRITE | SharedAccess::FILE_SHARE_DELETE,
                create_disposition,
                create_options: CreateOptions::empty(),
                path: path.to_owned(),
            }),
        );
        if status == NtStatus::SUCCESS { Ok(u32::from_le_bytes(rest[..4].try_into().unwrap())) } else { Err(status) }
    }

    fn open_file(disk: &mut Disk, path: &str) -> Result<u32, NtStatus> {
        open_with(disk, path, DesiredAccess::GENERIC_READ, CreateDisposition::FILE_OPEN)
    }

    fn create(disk: &mut Disk, path: &str) -> Result<u32, NtStatus> {
        open_with(disk, path, DesiredAccess::GENERIC_ALL | DesiredAccess::DELETE, CreateDisposition::FILE_OPEN_IF)
    }

    fn read(disk: &mut Disk, file: u32) -> Vec<u8> {
        let request = DeviceReadRequest { device_io_request: header(file, MajorFunction::Read), length: 1000, offset: 0 };
        let (status, rest) = ask(disk, ServerDriveIoRequest::DeviceReadRequest(request));
        assert_eq!(status, NtStatus::SUCCESS);
        rest[4..].to_vec()
    }

    fn set(disk: &mut Disk, file: u32, set_buffer: FileInformationClass) -> NtStatus {
        let request = ServerDriveSetInformationRequest { device_io_request: header(file, MajorFunction::SetInformation), set_buffer };
        ask(disk, ServerDriveIoRequest::ServerDriveSetInformationRequest(request)).0
    }

    fn close(disk: &mut Disk, file: u32) {
        let request = DeviceCloseRequest { device_io_request: header(file, MajorFunction::Close) };
        assert_eq!(ask(disk, ServerDriveIoRequest::DeviceCloseRequest(request)).0, NtStatus::SUCCESS);
    }

    fn list(disk: &mut Disk, pattern: &str) -> Vec<String> {
        let folder = open_file(disk, "\\").unwrap();
        let mut names = Vec::new();
        loop {
            let mut device_io_request = header(folder, MajorFunction::DirectoryControl);
            device_io_request.minor_function = MinorFunction::IRP_MN_QUERY_DIRECTORY;
            let (status, rest) = ask(
                disk,
                ServerDriveIoRequest::ServerDriveQueryDirectoryRequest(ServerDriveQueryDirectoryRequest {
                    device_io_request,
                    file_info_class_lvl: FileInformationClassLevel::FILE_BOTH_DIRECTORY_INFORMATION,
                    initial_query: u8::from(names.is_empty()),
                    path: pattern.to_owned(),
                }),
            );
            if status != NtStatus::SUCCESS {
                break;
            }
            // Délka odpovědi, 60 bajtů údajů, délka jména, 4 bajty, délka krátkého jména a samo krátké jméno.
            let length = usize::try_from(u32::from_le_bytes(rest[64..68].try_into().unwrap())).unwrap();
            let units: Vec<u16> = rest[97..97 + length].chunks_exact(2).map(|pair| u16::from_le_bytes([pair[0], pair[1]])).collect();
            names.push(String::from_utf16(&units).unwrap());
        }
        close(disk, folder);
        names.retain(|name| name != "." && name != "..");
        names.sort();
        names
    }

    #[test]
    fn files_go_both_ways_with_czech_names() {
        let folder = Folder::new();
        let mut disk = folder.disk();
        let file = create(&mut disk, "\\Příliš žluťoučký.txt").unwrap();
        let text = "kůň úpěl";
        assert_eq!(write(&mut disk, file, 0, text), NtStatus::SUCCESS);
        let request = DeviceFlushBuffersRequest { device_io_request: header(file, MajorFunction::FlushBuffers) };
        assert_eq!(ask(&mut disk, ServerDriveIoRequest::DeviceFlushBuffersRequest(request)).0, NtStatus::SUCCESS);
        // 1. 1. 2020 v desetinách mikrosekundy od roku 1601.
        let time = 132_223_104_000_000_000;
        let times = FileBasicInformation { creation_time: 0, last_access_time: 0, last_write_time: time, change_time: 0, file_attributes: FileAttributes::empty() };
        assert_eq!(set(&mut disk, file, FileInformationClass::Basic(times)), NtStatus::SUCCESS);
        close(&mut disk, file);

        let path = folder.shared().join("Příliš žluťoučký.txt");
        assert_eq!(fs::read_to_string(&path).unwrap(), text);
        assert_eq!(fs::metadata(&path).unwrap().modified().unwrap(), std::time::UNIX_EPOCH + Duration::from_secs(1_577_836_800));
        assert_eq!(list(&mut disk, "\\*"), ["Příliš žluťoučký.txt"]);

        let file = create(&mut disk, "\\Příliš žluťoučký.txt").unwrap();
        assert_eq!(read(&mut disk, file), text.as_bytes());
        let name = FileRenameInformation { replace_if_exists: Boolean::False, file_name: "\\ďábelské ódy.txt".into() };
        assert_eq!(set(&mut disk, file, FileInformationClass::Rename(name)), NtStatus::SUCCESS);
        close(&mut disk, file);
        assert_eq!(list(&mut disk, "\\*"), ["ďábelské ódy.txt"]);

        let file = create(&mut disk, "\\ďábelské ódy.txt").unwrap();
        assert_eq!(set(&mut disk, file, FileInformationClass::Disposition(FileDispositionInformation { delete_pending: 1 })), NtStatus::SUCCESS);
        close(&mut disk, file);
        assert!(list(&mut disk, "\\*").is_empty());
    }

    fn write(disk: &mut Disk, file: u32, offset: u64, text: &str) -> NtStatus {
        let request = DeviceWriteRequest { device_io_request: header(file, MajorFunction::Write), offset, write_data: text.into() };
        ask(disk, ServerDriveIoRequest::DeviceWriteRequest(request)).0
    }

    #[test]
    fn writes_go_to_the_end_of_the_file_when_the_server_says_so() {
        let folder = Folder::new();
        fs::write(folder.shared().join("log.txt"), "jedna").unwrap();
        let mut disk = folder.disk();
        let append = DesiredAccess::FILE_APPEND_DATA_OR_FILE_ADD_SUBDIRECTORY | DesiredAccess::SYNCHRONIZE;
        let file = open_with(&mut disk, "\\log.txt", append, CreateDisposition::FILE_OPEN).unwrap();
        // Samé jedničky znamenají konec souboru (MS-RDPEFS 2.2.1.4.4), jiné místo mimo rozsah je chyba.
        for text in [", dvě", ", tři"] {
            assert_eq!(write(&mut disk, file, u64::MAX, text), NtStatus::SUCCESS);
        }
        assert_eq!(write(&mut disk, file, u64::MAX - 1, "x"), NtStatus::INVALID_PARAMETER);
        close(&mut disk, file);
        assert_eq!(fs::read_to_string(folder.shared().join("log.txt")).unwrap(), "jedna, dvě, tři");
    }

    #[cfg(target_vendor = "apple")]
    #[test]
    fn decomposed_names_look_composed_to_windows() {
        let folder = Folder::new();
        // „č“ jako písmeno a háček zvlášť, tak ukládaly jména starší disky Macu.
        fs::write(folder.shared().join("c\u{30C}aj.txt"), "zelený").unwrap();
        let mut disk = folder.disk();
        assert_eq!(list(&mut disk, "\\*"), ["čaj.txt"]);
        assert_eq!(list(&mut disk, "\\ča*"), ["čaj.txt"]);
        let file = open_file(&mut disk, "\\čaj.txt").unwrap();
        assert_eq!(read(&mut disk, file), "zelený".as_bytes());
    }

    #[test]
    fn nothing_leads_out_of_the_folder() {
        let folder = Folder::new();
        fs::create_dir(folder.shared().join("dovnitr")).unwrap();
        let mut disk = folder.disk();
        let absolute = folder.0.join("tajne.txt").to_str().unwrap().to_owned();
        for path in ["\\..\\tajne.txt", "..\\tajne.txt", "\\dovnitr\\..\\..\\tajne.txt", "\\../tajne.txt", "\\.\\..\\tajne.txt", "\\\\?\\C:\\Windows\\win.ini", &absolute] {
            assert!(open_file(&mut disk, path).is_err(), "{path}");
            assert!(create(&mut disk, path).is_err(), "{path}");
        }
        fs::write(folder.shared().join("moje.txt"), "moje").unwrap();
        let file = create(&mut disk, "\\moje.txt").unwrap();
        let name = FileRenameInformation { replace_if_exists: Boolean::True, file_name: "\\..\\tajne.txt".into() };
        assert_ne!(set(&mut disk, file, FileInformationClass::Rename(name)), NtStatus::SUCCESS);
        assert_eq!(fs::read_to_string(folder.0.join("tajne.txt")).unwrap(), "tajné");
    }

    #[cfg(unix)]
    #[test]
    fn symbolic_links_are_not_followed() {
        let folder = Folder::new();
        let mut disk = folder.disk();
        std::os::unix::fs::symlink(folder.0.join("tajne.txt"), folder.shared().join("odkaz.txt")).unwrap();
        std::os::unix::fs::symlink(&folder.0, folder.shared().join("ven")).unwrap();
        for path in ["\\odkaz.txt", "\\ven\\tajne.txt", "\\ven\\novy.txt", "\\ven"] {
            assert!(open_file(&mut disk, path).is_err(), "{path}");
            assert!(create(&mut disk, path).is_err(), "{path}");
        }
        assert!(!folder.0.join("novy.txt").exists());
        assert_eq!(fs::read_to_string(folder.0.join("tajne.txt")).unwrap(), "tajné");
    }

    #[test]
    fn a_missing_folder_leaves_the_session_without_a_disk() {
        let statistics = Arc::new(Statistics::default());
        for directory in ["/neexistuje/nikde", "relativni", "C:\\neexistuje\\nikde"] {
            let product = Factory { directory: directory.into(), statistics: Arc::clone(&statistics) }.build_rdpdr_backend().unwrap();
            assert!(product.initial_drives().is_empty());
            assert_eq!(statistics.folder(), FOLDER_FAILED);
        }
        let folder = Folder::new();
        let product = Factory { directory: folder.shared(), statistics }.build_rdpdr_backend().unwrap();
        assert_eq!(product.initial_drives(), [RdpdrDrive::new(DEVICE, "RemoteApps".into())]);
        assert!(product.ports().is_empty() && product.printers().is_empty() && !product.drive_hotplug());
    }

    /// Disk, který každou žádost vyřizuje dlouho.
    #[derive(Debug)]
    struct Slow(Duration);

    impl_as_any!(Slow);

    impl RdpdrBackend for Slow {
        fn handle_server_device_announce_response(&mut self, _: ServerDeviceAnnounceResponse) -> PduResult<()> {
            Ok(())
        }

        fn handle_scard_call(&mut self, _: DeviceControlRequest<ScardIoCtlCode>, _: ScardCall) -> Messages {
            Ok(Vec::new())
        }

        fn handle_drive_io_request(&mut self, request: ServerDriveIoRequest) -> Messages {
            std::thread::sleep(self.0);
            let ServerDriveIoRequest::DeviceCloseRequest(request) = request else { return Ok(Vec::new()) };
            let response = ironrdp_rdpdr::pdu::efs::DeviceCloseResponse {
                device_io_response: ironrdp_rdpdr::pdu::efs::DeviceIoResponse::new(request.device_io_request, NtStatus::SUCCESS),
            };
            Ok(vec![ironrdp_rdpdr::pdu::RdpdrPdu::DeviceCloseResponse(response).into()])
        }
    }

    fn slow(delay: Duration) -> Disk {
        let (jobs, job_receiver) = channel();
        let (reply_sender, replies) = channel();
        std::thread::spawn(move || serve(Slow(delay), &job_receiver, &reply_sender));
        Disk { jobs: Some(jobs), replies, waiting: VecDeque::new(), stale: 0, statistics: Arc::default() }
    }

    fn request(completion_id: u32) -> ServerDriveIoRequest {
        let mut device_io_request = header(0, MajorFunction::Close);
        device_io_request.completion_id = completion_id;
        ServerDriveIoRequest::DeviceCloseRequest(DeviceCloseRequest { device_io_request })
    }

    fn completions(messages: &[SvcMessage]) -> Vec<u32> {
        messages.iter().map(|message| u32::from_le_bytes(message.encode_unframed_pdu().unwrap()[8..12].try_into().unwrap())).collect()
    }

    #[test]
    fn a_slow_disk_holds_the_session_only_once_and_answers_later_in_order() {
        let mut disk = slow(Duration::from_millis(60));
        let started = Instant::now();
        for id in 0..10 {
            assert!(disk.handle_drive_io_request(request(id)).unwrap().is_empty());
        }
        assert!(started.elapsed() < Duration::from_millis(55), "relace čekala {:?}", started.elapsed());
        let mut answered = Vec::new();
        while answered.len() < 10 && started.elapsed() < Duration::from_secs(10) {
            std::thread::sleep(Duration::from_millis(5));
            answered.extend(completions(&disk.poll_deferred_messages().unwrap()));
        }
        assert_eq!(answered, (0..10).collect::<Vec<_>>());
    }

    #[test]
    fn answers_from_before_a_restart_are_dropped() {
        let mut disk = slow(Duration::from_millis(40));
        for id in 0..3 {
            assert!(disk.handle_drive_io_request(request(id)).unwrap().is_empty());
        }
        disk.reset().unwrap();
        let mut answered = completions(&disk.handle_drive_io_request(request(9)).unwrap());
        let deadline = Instant::now() + Duration::from_secs(5);
        while answered.is_empty() && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(5));
            answered.extend(completions(&disk.poll_deferred_messages().unwrap()));
        }
        assert_eq!(answered, [9]);
    }

    #[test]
    fn large_reads_count_with_their_answers() {
        let mut disk = slow(Duration::from_secs(5));
        let read = DeviceReadRequest { device_io_request: header(0, MajorFunction::Read), length: 1 << 20, offset: 0 };
        let accepted = (0..MAXIMUM_WAITING).take_while(|_| disk.handle_drive_io_request(ServerDriveIoRequest::DeviceReadRequest(read.clone())).is_ok()).count();
        assert_eq!(accepted, MAXIMUM_WAITING_BYTES / MAXIMUM_REPLY);
    }

    #[test]
    fn a_server_cannot_queue_requests_without_end() {
        let mut disk = slow(Duration::from_secs(5));
        let accepted = (0..).take_while(|id| disk.handle_drive_io_request(request(*id)).is_ok()).count();
        assert_eq!(accepted, MAXIMUM_WAITING);
        // Zaseknutý disk nesmí zdržet ani konec relace.
        let started = Instant::now();
        drop(disk);
        assert!(started.elapsed() < Duration::from_secs(1));
    }
}
