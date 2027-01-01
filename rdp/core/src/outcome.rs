//! Proč relace skončila, v pojmech, se kterými umí aplikace něco udělat.

use std::error::Error;
use std::io;

use ironrdp_connector::{ConnectorError, ConnectorErrorKind};
use ironrdp_tls::OtherEndpoint;

pub const CLOSED_LOCALLY: i32 = 0;
pub const CLOSED_BY_SERVER: i32 = 1;
pub const CONNECTION_LOST: i32 = 2;
pub const WRONG_CREDENTIALS: i32 = 3;
pub const ACCOUNT_REFUSED: i32 = 4;
pub const NLA_UNAVAILABLE: i32 = 5;
pub const CERTIFICATE_REFUSED: i32 = 6;
pub const TIMED_OUT: i32 = 7;
pub const UNREACHABLE: i32 = 8;
pub const FAILED: i32 = 9;

/// Kolik znaků z adresy cíle přesměrování ukázat.
const MAXIMUM_TARGET: usize = 80;

#[derive(Debug, PartialEq, Eq)]
pub struct Outcome {
    pub reason: i32,
    pub detail: String,
}

impl Outcome {
    pub fn new(reason: i32, detail: impl Into<String>) -> Self {
        Self { reason, detail: detail.into() }
    }

    pub fn failed(detail: impl Into<String>) -> Self {
        Self::new(FAILED, detail)
    }

    /// Server poslal klienta na jiný počítač. Není to výpadek sítě, aplikace tedy spojení sama neobnoví.
    pub fn redirected(target: &str) -> Self {
        Self::failed(format!(
            "Server připojení předává jinému počítači ({}). Heslo mu aplikace neposlala. Jestli se k němu chceš připojit, přidej ho jako samostatné připojení.",
            shown(target)
        ))
    }

    /// Připojení se nepodařilo dokončit.
    pub fn of_connecting(error: &ConnectorError) -> Self {
        if let Some(target) = other_endpoint(error) {
            return Self::redirected(target);
        }
        let detail = chain(error);
        match error.kind() {
            ConnectorErrorKind::Credssp(cause) => Self::new(cause.nstatus.map_or(FAILED, |status| login_reason(status.0)), detail),
            // NLA prošlo, ale účet se nesmí přihlásit vzdáleně.
            ConnectorErrorKind::AccessDenied => Self::new(ACCOUNT_REFUSED, detail),
            ConnectorErrorKind::Negotiation(_) => Self::new(NLA_UNAVAILABLE, detail),
            _ => match network_error(error) {
                Some(io::ErrorKind::TimedOut) => Self::new(TIMED_OUT, detail),
                Some(_) => Self::new(UNREACHABLE, detail),
                None => Self::failed(detail),
            },
        }
    }

    /// Navázaná relace skončila chybou. Obnovovat má smysl jen spojení ztracené sítí.
    pub fn of_session(error: &(dyn Error + 'static)) -> Self {
        Self::new(if network_error(error).is_some() { CONNECTION_LOST } else { FAILED }, chain(error))
    }
}

/// Odmítnutí podle kódu NTSTATUS, který server poslal místo přihlášení.
fn login_reason(status: u32) -> i32 {
    match status {
        // Zakázaný, zamčený nebo prošlý účet, omezení doby a místa přihlášení, prošlé heslo.
        0xC000_006E | 0xC000_006F | 0xC000_0070 | 0xC000_0071 | 0xC000_0072 | 0xC000_015B | 0xC000_0193 | 0xC000_0224 | 0xC000_0234 => ACCOUNT_REFUSED,
        // Nedostupný řadič, zakázané NTLM, rozbitá důvěra s doménou nebo rozdíl hodin: heslo může být správné.
        0xC000_005E | 0xC000_005F | 0xC000_00BB | 0xC000_0133 | 0xC000_018A..=0xC000_018D | 0xC000_0192 | 0xC000_0418 => FAILED,
        _ => WRONG_CREDENTIALS,
    }
}

/// Chyba sítě v řetězci příčin. `io::Error` nese i chyby TLS a vlastní chyby knihoven, ty se nepočítají.
fn network_error(error: &(dyn Error + 'static)) -> Option<io::ErrorKind> {
    use io::ErrorKind::*;
    let mut current = Some(error);
    while let Some(error) = current {
        if let Some(io) = error.downcast_ref::<io::Error>()
            && matches!(
                io.kind(),
                ConnectionRefused | ConnectionReset | ConnectionAborted | NotConnected | BrokenPipe | UnexpectedEof | TimedOut
                    | HostUnreachable | NetworkUnreachable | NetworkDown | AddrNotAvailable
            )
        {
            return Some(io.kind());
        }
        current = error.source();
    }
    None
}

/// Kam spojení vedlo, když ho před odesláním hesla zastavila ironrdp-tls.
fn other_endpoint<'a>(error: &'a (dyn Error + 'static)) -> Option<&'a str> {
    let mut current = Some(error);
    while let Some(error) = current {
        let inner = error.downcast_ref::<io::Error>().and_then(io::Error::get_ref);
        if let Some(OtherEndpoint(target)) = inner.and_then(|inner| inner.downcast_ref()) {
            return Some(target);
        }
        current = error.source();
    }
    None
}

/// Jméno, které poslal server, do hlášky: jen znaky, které do adresy patří, a zkrácené.
fn shown(target: &str) -> String {
    let mut clean = target.chars().filter(|character| character.is_alphanumeric() || "-._:[]%".contains(*character));
    let mut text: String = clean.by_ref().take(MAXIMUM_TARGET).collect();
    if clean.next().is_some() {
        text.push('…');
    }
    text
}

fn chain(error: &(dyn Error + 'static)) -> String {
    let mut text = error.to_string();
    let mut current = error.source();
    while let Some(cause) = current {
        let cause_text = cause.to_string();
        if !text.contains(&cause_text) {
            text = format!("{text}: {cause_text}");
        }
        current = cause.source();
    }
    text
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn login_statuses() {
        assert_eq!(login_reason(0xC000_006D), WRONG_CREDENTIALS);
        assert_eq!(login_reason(0xC000_0234), ACCOUNT_REFUSED);
        assert_eq!(login_reason(0xC000_005E), FAILED);
        assert_eq!(login_reason(0xC000_0418), FAILED);
    }

    #[derive(Debug)]
    struct Wrapped(io::Error);
    impl std::fmt::Display for Wrapped {
        fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
            f.write_str("čtení")
        }
    }
    impl Error for Wrapped {
        fn source(&self) -> Option<&(dyn Error + 'static)> {
            Some(&self.0)
        }
    }

    #[test]
    fn only_network_errors_are_lost_connections() {
        let lost = Outcome::of_session(&Wrapped(io::Error::new(io::ErrorKind::ConnectionReset, "reset")));
        assert_eq!(lost, Outcome::new(CONNECTION_LOST, "čtení: reset"));
        assert_eq!(Outcome::of_session(&std::fmt::Error).reason, FAILED);
        // Chyba certifikátu nebo TLS se netváří jako výpadek sítě.
        assert_eq!(Outcome::of_session(&Wrapped(io::Error::other("tls"))).reason, FAILED);
        assert_eq!(Outcome::of_session(&Wrapped(io::Error::new(io::ErrorKind::InvalidData, "tls"))).reason, FAILED);
    }

    #[test]
    fn a_redirection_says_where_it_leads() {
        let error = ironrdp_connector::custom_err!("TLS upgrade", io::Error::other(OtherEndpoint("jiny.firma.cz:3389".into())));
        let outcome = Outcome::of_connecting(&error);
        assert_eq!(outcome, Outcome::redirected("jiny.firma.cz:3389"));
        assert_eq!(outcome.reason, FAILED);
        assert!(outcome.detail.contains("(jiny.firma.cz:3389)"), "{}", outcome.detail);

        assert_eq!(shown("zlý\n\u{202E}server\0 (x):3389"), "zlýserverx:3389");
        assert_eq!(shown(&"a".repeat(MAXIMUM_TARGET)), "a".repeat(MAXIMUM_TARGET));
        assert_eq!(shown(&"a".repeat(5000)), "a".repeat(MAXIMUM_TARGET) + "…");
    }
}
