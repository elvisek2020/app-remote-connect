//! Zapamatované certifikáty serverů: jeden řádek `server otisk` na server.

use std::collections::BTreeMap;
use std::path::PathBuf;
use std::{fs, io};

use sha2::{Digest as _, Sha256};

#[derive(Debug, PartialEq, Eq)]
pub enum Verdict {
    Known,
    Unknown,
    /// Server se dřív prokázal jiným certifikátem.
    Changed { previous: String },
}

#[derive(Clone)]
pub struct Pins {
    file: PathBuf,
    entries: BTreeMap<String, String>,
}

impl Pins {
    /// Nečitelný nebo poškozený soubor je chyba, ne prázdný seznam: jinak by se změněný
    /// certifikát tvářil jako nový.
    pub fn load(file: PathBuf) -> anyhow::Result<Self> {
        let text = match fs::read_to_string(&file) {
            Ok(text) => text,
            Err(error) if error.kind() == io::ErrorKind::NotFound => String::new(),
            Err(error) => return Err(error.into()),
        };
        let mut entries = BTreeMap::new();
        for line in text.lines() {
            let Some((server, print)) = line.split_once(' ') else {
                anyhow::bail!("poškozený řádek v {}: {line}", file.display());
            };
            entries.insert(server.to_owned(), print.to_owned());
        }
        Ok(Self { file, entries })
    }

    pub fn check(&self, server: &str, print: &str) -> Verdict {
        match self.entries.get(&server.to_lowercase()) {
            None => Verdict::Unknown,
            Some(known) if known == print => Verdict::Known,
            Some(known) => Verdict::Changed { previous: known.clone() },
        }
    }

    pub fn remember(&mut self, server: &str, print: &str) -> io::Result<()> {
        self.entries.insert(server.to_lowercase(), print.to_owned());
        let text: String = self.entries.iter().map(|(server, print)| format!("{server} {print}\n")).collect();
        fs::write(&self.file, text)
    }
}

pub fn fingerprint(der: &[u8]) -> String {
    let hex: Vec<String> = Sha256::digest(der).iter().map(|byte| format!("{byte:02X}")).collect();
    format!("SHA256:{}", hex.join(":"))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn file(name: &str) -> PathBuf {
        let file = std::env::temp_dir().join(format!("rdp-spike-{}-{name}", std::process::id()));
        let _ = fs::remove_file(&file);
        file
    }

    #[test]
    fn remembers_across_runs_and_notices_a_change() {
        let file = file("pins");
        let mut pins = Pins::load(file.clone()).unwrap();
        assert_eq!(pins.check("PC.local:3389", "A"), Verdict::Unknown);
        pins.remember("PC.local:3389", "A").unwrap();
        let pins = Pins::load(file).unwrap();
        assert_eq!(pins.check("pc.local:3389", "A"), Verdict::Known);
        assert_eq!(pins.check("pc.local:3389", "B"), Verdict::Changed { previous: "A".into() });
        assert_eq!(pins.check("pc.local:3390", "A"), Verdict::Unknown);
    }

    #[test]
    fn a_damaged_file_is_an_error() {
        let file = file("damaged");
        fs::write(&file, "nesmysl\n").unwrap();
        assert!(Pins::load(file).is_err());
    }
}
