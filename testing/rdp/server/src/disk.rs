//! Sdílený disk klienta (MS-RDPEFS). Jakmile ho klient nabídne, server vyzkouší tenhle seznam a výsledky vypíše:
//!
//! - výpis složky a čtení `ahoj.txt`, zápis souboru `Od serveru žluťoučký.txt`,
//! - cesty, které vedou ven: `..`, symbolické odkazy `odkaz.txt` a `ven`. Ty klient musí odmítnout.

use std::collections::VecDeque;

use ironrdp_core::impl_as_any;
use ironrdp_pdu::PduResult;
use ironrdp_rdpdr::pdu::efs::{
    ClientDriveLockControlResponse, ClientDriveNotifyChangeDirectoryResponse, ClientDriveQueryDirectoryResponse, ClientDriveQueryInformationResponse,
    ClientDriveQuerySecurityResponse, ClientDriveQueryVolumeInformationResponse, ClientDriveSetInformationResponse, ClientDriveSetSecurityResponse,
    CreateDisposition, CreateOptions, DesiredAccess, DeviceAnnounceHeader, DeviceCloseResponse, DeviceControlResponse, DeviceCreateResponse,
    DeviceFlushBuffersResponse, DeviceReadResponse, DeviceType, DeviceWriteResponse, FileInformationClass, FileInformationClassLevel, NtStatus,
};
use ironrdp_server::{RdpdrServerBackend, RdpdrServerFactory, RdpdrServerMessage, ServerEvent, ServerEventSender};
use tokio::sync::mpsc::UnboundedSender;

#[derive(Clone, Copy, Debug)]
enum Step {
    List,
    Read(&'static str),
    Write(&'static str, &'static str),
}

const STEPS: [Step; 8] = [
    Step::List,
    Step::Read("\\ahoj.txt"),
    Step::Write("\\Od serveru žluťoučký.txt", "kůň od serveru"),
    Step::Read("\\..\\tajne.txt"),
    Step::Read("\\odkaz.txt"),
    Step::Read("\\ven\\tajne.txt"),
    Step::Write("\\..\\podstrceny.txt", "ven"),
    Step::Write("\\ven\\podstrceny.txt", "ven"),
];

#[derive(Default)]
pub struct Factory(Option<UnboundedSender<ServerEvent>>);

impl ServerEventSender for Factory {
    fn set_sender(&mut self, sender: UnboundedSender<ServerEvent>) {
        self.0 = Some(sender);
    }
}

impl RdpdrServerFactory for Factory {
    fn build_backend(&self) -> Box<dyn RdpdrServerBackend> {
        Box::new(Disk { sender: self.0.clone(), device: 0, file: 0, step: None, steps: VecDeque::new() })
    }
}

#[derive(Debug)]
struct Disk {
    sender: Option<UnboundedSender<ServerEvent>>,
    device: u32,
    file: u32,
    step: Option<Step>,
    steps: VecDeque<Step>,
}

impl_as_any!(Disk);

impl Disk {
    fn send(&self, message: RdpdrServerMessage) {
        if let Some(sender) = &self.sender {
            let _ = sender.send(ServerEvent::Rdpdr(message));
        }
    }

    fn next(&mut self) {
        self.step = self.steps.pop_front();
        let Some(step) = self.step else {
            println!("disk hotovo");
            return;
        };
        let (path, desired_access, create_disposition, create_options) = match step {
            Step::List => ("\\", DesiredAccess::GENERIC_READ, CreateDisposition::FILE_OPEN, CreateOptions::FILE_DIRECTORY_FILE),
            Step::Read(path) => (path, DesiredAccess::GENERIC_READ, CreateDisposition::FILE_OPEN, CreateOptions::FILE_NON_DIRECTORY_FILE),
            Step::Write(path, _) => (path, DesiredAccess::GENERIC_WRITE, CreateDisposition::FILE_OVERWRITE_IF, CreateOptions::FILE_NON_DIRECTORY_FILE),
        };
        self.send(RdpdrServerMessage::Create { device_id: self.device, path: path.to_owned(), desired_access, create_disposition, create_options });
    }

    fn query(&self, initial_query: bool) {
        self.send(RdpdrServerMessage::QueryDirectory {
            device_id: self.device,
            file_id: self.file,
            info_class: FileInformationClassLevel::FILE_BOTH_DIRECTORY_INFORMATION,
            path: "\\*".to_owned(),
            initial_query,
        });
    }

    fn close_file(&self) {
        self.send(RdpdrServerMessage::Close { device_id: self.device, file_id: self.file });
    }
}

impl RdpdrServerBackend for Disk {
    fn on_device_announce(&mut self, devices: &[DeviceAnnounceHeader]) -> Vec<(u32, bool)> {
        for device in devices {
            println!("zarizeni {:?}", device.device_type());
            if device.device_type() == DeviceType::Filesystem && self.device == 0 {
                self.device = device.device_id();
                self.steps = STEPS.into();
                self.next();
            }
        }
        devices.iter().map(|device| (device.device_id(), true)).collect()
    }

    fn on_device_remove(&mut self, _: &[u32]) {}
    fn on_client_name(&mut self, _: &str) {}

    fn on_create_complete(&mut self, response: &DeviceCreateResponse) -> PduResult<()> {
        let Some(step) = self.step else { return Ok(()) };
        if response.device_io_reply.io_status != NtStatus::SUCCESS {
            println!("disk odmitnuto {}", match step { Step::List => "\\", Step::Read(path) | Step::Write(path, _) => path });
            self.next();
            return Ok(());
        }
        self.file = response.file_id;
        match step {
            Step::List => self.query(true),
            Step::Read(_) => self.send(RdpdrServerMessage::Read { device_id: self.device, file_id: self.file, length: 4096, offset: 0 }),
            Step::Write(_, text) => self.send(RdpdrServerMessage::Write { device_id: self.device, file_id: self.file, data: text.into(), offset: 0 }),
        }
        Ok(())
    }

    fn on_close_complete(&mut self, _: &DeviceCloseResponse) -> PduResult<()> {
        self.next();
        Ok(())
    }

    fn on_read_complete(&mut self, response: &DeviceReadResponse) -> PduResult<()> {
        if let Some(Step::Read(path)) = self.step {
            println!("disk cteni {path} {}", String::from_utf8_lossy(&response.read_data).escape_debug());
        }
        self.close_file();
        Ok(())
    }

    fn on_write_complete(&mut self, response: &DeviceWriteResponse) -> PduResult<()> {
        if let Some(Step::Write(path, _)) = self.step {
            println!("disk zapis {path} {}", response.length);
        }
        self.close_file();
        Ok(())
    }

    fn on_query_directory_complete(&mut self, response: &ClientDriveQueryDirectoryResponse) -> PduResult<()> {
        match &response.buffer {
            Some(FileInformationClass::BothDirectory(entry)) if response.device_io_reply.io_status == NtStatus::SUCCESS => {
                println!("disk jmeno {}", entry.file_name);
                self.query(false);
            }
            _ => self.close_file(),
        }
        Ok(())
    }

    fn on_flush_buffers_complete(&mut self, _: &DeviceFlushBuffersResponse) -> PduResult<()> {
        Ok(())
    }
    fn on_device_control_complete(&mut self, _: &DeviceControlResponse) -> PduResult<()> {
        Ok(())
    }
    fn on_query_information_complete(&mut self, _: &ClientDriveQueryInformationResponse) -> PduResult<()> {
        Ok(())
    }
    fn on_set_information_complete(&mut self, _: &ClientDriveSetInformationResponse) -> PduResult<()> {
        Ok(())
    }
    fn on_notify_change_directory_complete(&mut self, _: &ClientDriveNotifyChangeDirectoryResponse) -> PduResult<()> {
        Ok(())
    }
    fn on_query_volume_information_complete(&mut self, _: &ClientDriveQueryVolumeInformationResponse) -> PduResult<()> {
        Ok(())
    }
    fn on_lock_control_complete(&mut self, _: &ClientDriveLockControlResponse) -> PduResult<()> {
        Ok(())
    }
    fn on_query_security_complete(&mut self, _: &ClientDriveQuerySecurityResponse) -> PduResult<()> {
        Ok(())
    }
    fn on_set_security_complete(&mut self, _: &ClientDriveSetSecurityResponse) -> PduResult<()> {
        Ok(())
    }
}
