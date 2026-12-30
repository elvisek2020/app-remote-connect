# Vlastní klient pro vzdálený přístup (VNC/Apple Screen Sharing, RDP, SSH) pro iPad a Windows: technické požadavky, architektura a podklady pro PRD

Vlastní aplikace je technicky proveditelná, ale pro vaši klíčovou potřebu se ekonomicky nevyplatí: Royal TS 26.0 pro Windows (stable 11. 12. 2026) už umí přihlášení účtem macOS bez VNC hesla a bez registrace\[1\] a na iPadu existuje od prosince 2026 zdarma open-source Marionette, která mluví nativním protokolem Applu včetně High Performance.\[1\]\[2\]\[3\] Pokud aplikaci přesto stavíte (jako vlastní nástroj nebo učební projekt), doporučuji **sdílené jádro v Rustu + tenké nativní UI (SwiftUI/UIKit + Metal na iPadu, WPF/.NET na Windows)** a začít etapou „Apple přihlášení (SRP, typ 36/33) + škálování framebufferu“, protože právě tam je nejvíc nezdokumentovaného protokolu.

## TL;DR

- **Nejdřív otestujte hotová řešení (1 večer):** na Windows Royal TS 26.0 Free Edition (přihlášení účtem macOS potvrzeno, škálování do okna u verze 26 neověřeno), na iPadu Marionette (zdarma, GPL-3.0, iPadOS 26+) nebo Jump Desktop (14,99 USD jednorázově). Pokud jedno z nich splní „Apple login + fit-to-window“, vlastní vývoj je jen hobby.
- **Pokud stavíte:** jádro v Rustu (vlastní RFB 003.889 s Apple SRP typ 36/33, IronRDP, russh) testované přímo na vašem Macu, UI nativně; na Windows RDP přes vestavěný ActiveX ovladač Microsoftu (NLA/Kerberos/RD Gateway řeší OS), na iPadu IronRDP nebo pro firemní RDP rovnou Microsoft Windows App. Záloha: Flutter + Rust.
- **Hlavní rizika:** Apple typy 33/35/36 nejsou veřejně specifikované (jen reverse engineering z let 2025–2026), Screen Sharing měl v srpnu 2026 kriticky zneužívanou chybu CVE-2026-65400 (oprava macOS 26.6.1 / 15.7.9 / 14.8.9), typ 30 neautentizuje server, a připojování na firemní systémy vlastním klientem potřebuje souhlas firemní bezpečnosti.

## Key Findings

1. **macOS Screen Sharing není „obyčejné VNC“.** Mac posílá banner `RFB 003.889` (nezdokumentované rozšíření RFB 3.8) a nabízí security typy 30 (Diffie-Hellman), 33 (RSA), 36 (SRP) a 35 (Kerberos); typ 2 (VNC heslo) jen pokud je zapnuto „VNC viewers may control screen with password“.\[4\] Apple Screen Sharing.app zkouší pořadí 33 → 36 → 30.\[5\] Klient, který odpoví `003.008`, dostane holé RFB bez Apple rozšíření.\[4\] Právě tohle vysvětluje vaše zkušenosti: TigerVNC umí typ 30 (účet macOS), TightVNC jen typ 2 (VNC heslo).
2. **IANA rezervuje bloky 30–36 pro Apple, ale typy 33/35/36 nemají veřejnou specifikaci.** Ještě v průběhu roku 2026 projekt vncdotool tvrdil, že je „žádný klient mimo Apple nedekódoval“;\[6\] to už neplatí — v listopadu a prosinci 2026 je implementovaly Marionette (iOS), PR #12 do mRemoteNG/VncSharpCore (testováno proti macOS 27.3) a PR #17 projektu ai-remote-computer (24. 12. 2026).\[5\]\[7\] Jde ale o reverse engineering, ne o dokumentaci Applu.
3. **Typ 30 (Apple DH) je zastaralý a slabý:** 4096bitový prvočíselný modul, generátor 5, přihlašovací údaje zašifrované AES-128-ECB klíčem MD5(sdílené tajemství). Server se nijak neautentizuje, takže útočník v síti, který se vydává za Mac, heslo získá.\[4\] Klasické implementace (LibVNCClient, TigerVNC, vnc-rs fork) po přihlášení typem 30 pokračují **nešifrovaně**.\[8\]
4. **Typ 36 (SRP) je moderní cesta:** SRP-6a se SHA-512 nad 4096bitovou skupinou z RFC 5054, heslo natažené PBKDF2-HMAC-SHA512 (pozorováno 156 250 iterací, 32bajtová sůl), přihlášení trvá zhruba 0,9 s. Typ 33 navíc zašifruje uživatelské jméno RSA klíčem Macu a spustí SRP uvnitř RSA obálky.\[4\]\[7\] Sezení s Apple rozšířeními (003.889) má šifrovanou record vrstvu.\[4\]
5. **Praktické chyby, které musí PRD zachytit:** typový bajt 36 a první SRP zprávu je nutné poslat **jedním zápisem** do socketu — při rozdělení na dva zápisy, které dorazí spolu (typicky přes SSH tunel), macOS 15.6 spadne do smyčky, vytíží jádra a další přihlášení blokuje až do restartu `screensharingd`. Po neúspěšném přihlášení Mac zpožďuje další odpověď (1 s, 2,5 s a víc). Přihlásit se smí jen členové skupiny `com.apple.access_screensharing`.\[4\]
6. **Bezpečnost Screen Sharing 2026:** CVE-2026-65400 (obejití autentizace v SRP v `screensharingd`, běží jako root) Apple opravil 6. 8. 2026 v macOS Tahoe 26.6.1, Sequoia 15.7.9 a Sonoma 14.8.9;\[9\]\[10\] CISA ji 14. 8. přehodnotila ze 7,1 na 9,8 a 18. 8. zařadila do KEV, NCSC-NL hlásil aktivní zneužívání (kryptominery na Macích s otevřeným portem 5900).\[11\]\[12\] Už 27. 7. 2026 macOS 26.6 opravil jinou pre-auth chybu (CVE-2026-43760).\[9\]\[13\] Plyne z toho: port 5900 nikdy do internetu, jen LAN/VPN — což odpovídá vašemu rozhodnutí.
7. **RoyalVNCKit (MIT, Swift) je od 5. 10. 2026 archivovaný**; poslední vydání 1.1.0.\[14\]\[15\] Udržovaný fork v-fil/royalvnc přidává Apple kódování 1011 a 1001, SetServerScaling a Apple zprávy pro schránku.\[16\] Původní knihovna umí jen typ 30 („Apple Remote Desktop“), ne 33/36.\[14\]
8. **LibVNCClient (GPL-2.0+)** umí typ 30; PR #698 (typy 33/35/36) a issue #696 (High Performance) jsou z března–června 2026 rozpracované. Poslední tag je 0.9.15 z 22. 12. 2024 a bezpečnostní opravy z roku 2026 jsou jen v masteru, ne v tagovaném vydání.\[17\]\[18\]\[19\]
9. **RDP knihovny jsou zdravé:** FreeRDP (Apache-2.0) vydalo 3.35.0 dne 18. 12. 2026, iOS klient byl „oživen“ ve 3.28.0 (6. 7. 2026).\[20\]\[21\] IronRDP (Rust, MIT OR Apache-2.0, meta-crate ironrdp 0.17.0) má sans-I/O jádro, .NET a WASM bindingy a používají ho Devolutions Gateway, Cloudflare Access a Teleport.\[22\]\[23\]\[24\]
10. **NTLM se vypíná:** NTLMv1 je odstraněn z Windows 11 24H2 a Windows Serveru 2025; od 13. 10. 2026 je BlockNtlmv1SSO ve výchozím stavu Enforce; síťové NTLM bude ve výchozím stavu vypnuto až v příští velké verzi Windows Serveru (bez data).\[25\]\[26\]\[27\] Vlastní RDP klient pro firmu tedy musí zvládat Kerberos — to je na iPadu nejtěžší část.

## Details

### 1. Protokoly: co musí klient umět proti aktuálnímu macOS Screen Sharing

**Handshake a autentizace**

| Prvek | Hodnota | Stav dokumentace |
|---|---|---|
| Verze RFB | `003.889` (Apple), fallback `003.008` | Apple nedokumentuje; ověřeno komunitou |
| Typ 2 | VNC heslo (DES), jen pokud zapnuto; uživatel = host, session-select | RFC 6143 |
| Typ 30 | DH 4096 bit, g=5, AES-128-ECB, MD5 | Komunitní (rfbproto, LibVNC) |
| Typ 33 | RSA (jméno) + SRP uvnitř | Reverse engineering 2026 |
| Typ 35 | Kerberos | Nedokumentováno, bez veřejné implementace v MVP |
| Typ 36 | SRP-6a, SHA-512, RFC 5054 4096, PBKDF2 | Reverse engineering 2026 |
| Pořadí Applu | 33 → 36 → 30 | Pozorováno |
| Doba SRP | ~0,9 s | Pozorováno (Marionette) |
| Oprávnění | skupina `com.apple.access_screensharing` | Pozorováno |

Doporučená politika klienta: preferovat 33/36; typ 30 jen po explicitním povolení uživatelem a ideálně jen přes SSH tunel; **nikdy automaticky nespadnout na typ 30 po neúspěšném SRP** (doporučení dokumentace Marionette i logiky ochrany proti downgrade útoku).\[4\]

**Kódování, Retina, monitory, schránka**

- Standardní RFB kódování (Raw, CopyRect, Zlib, Tight, ZRLE) funguje i proti Macu v režimu „plain RFB“. Apple má vlastní kódování 1011 a 1001 (implementuje je fork v-fil/royalvnc; Marionette má dekodér 1011 testovaný pod AddressSanitizerem).\[16\]
- **High Performance** režim přenáší video přes SRTP a podle autorů LibVNC issue #696 je kompatibilní se všemi typy autentizace 30/33/35/36.\[4\]\[17\] Jde o nejhůř zdokumentovanou část — patří až za MVP.
- **Retina:** souřadnice jsou v pixelech framebufferu (na 2× displeji 1024 × 768 bodů jde x od 0 do 2047). Reálné Macy posílají obří plochy — testovací Mac mini v dokumentaci Marionette měl displeje 6016 × 3384 a 5120 × 2880.\[4\] Škálování do okna lze řešit **na klientu** (vždy funguje, ale přenáší plné rozlišení) nebo **zprávou SetServerScaling** (Mac posílá menší obraz, šetří síť; implementováno ve forku v-fil). Pro MVP stačí klientské škálování s GPU (Metal / Direct3D).
- **Více monitorů:** Apple rozšíření mají výběr obrazovky („session select“, výběr displeje) — Royal TS 26 to uvádí jako „ARD screen selection support“.\[1\]
- **Schránka:** Apple má vlastní zprávy pro schránku (fork v-fil je implementuje); klasický RFB ClientCutText/ServerCutText je jen Latin-1 text.
- **Klávesnice:** RFB posílá X11 keysymy; Apple rozšíření přidávají i další vstupy (trackpad gesta). Mapování modifikátorů viz kapitoly 6 a 7.
- **Zvuk:** Screen Sharing přenáší zvuk jen v High Performance režimu (neověřeno v tomto výzkumu) — mimo MVP.
- **Další Apple funkce:** přenos souborů, drag and drop, curtain mode, vlastní (virtuální) sezení jiného uživatele — mimo MVP.\[4\]

**Omezení na straně Macu (z velké části neověřeno v tomto výzkumu, nutno otestovat v etapě 0):**

| Situace | Dopad | Doporučení do PRD |
|---|---|---|
| Spánek Macu | Port 5900 nedostupný | Nastavit „Probouzet při přístupu k síti“, případně Wake-on-LAN v aplikaci |
| FileVault po restartu | Screen Sharing není k dispozici před odemčením disku | Dokumentovat; neřešit v MVP |
| Mac bez monitoru | Může mít nízké/divné rozlišení | Test s headless Macem; případně dummy HDMI |
| Souběh se Vzdálenou správou | Mac nabízí stejné typy | Test obou konfigurací |
| Typ 2 po vypnutí | Zmizí až po restartu `screensharingd` | Pozorováno; jen informativně |

### 2. RDP: požadavky

| Požadavek | Detail | Dopad na klienta |
|---|---|---|
| NLA / CredSSP | Výchozí na moderních Windows | Povinné |
| TLS | Ověření certifikátu serveru | TOFU + pinning |
| Kerberos | Nutný s ústupem NTLM | Na iPadu riziko (KDC dostupné jen přes VPN) |
| NTLM | v1 odstraněn; síťové NTLM vypnuto v příští velké verzi | Nespoléhat na NTLM |
| GFX / H.264 (AVC) | FreeRDP 3.31.0 zrychlil YUV dekodér; 3.26.0 VideoToolbox na macOS | Hardwarové dekódování |
| RD Gateway | Firmy často vyžadují | FreeRDP i Windows App umí\[28\] |
| Dynamické rozlišení | Display Control kanál | Změna velikosti okna / Stage Manager |
| Schránka | cliprdr | Text v MVP |
| Entra ID | „Microsoft Entra authentication“ v Windows App: Windows ✅, macOS ❌, iOS/iPadOS ❌ | Mimo scope vlastního klienta |

Klíčový závěr: Microsoft vlastní klient pro iPad (Windows App) podle tabulky Microsoft Learn ani sám nepodporuje přihlášení Entra ID pro RDP na iPadu.\[29\]\[30\] Vlastní klient to realisticky nezvládne. Pro firemní Windows tedy na iPadu doporučuji **Microsoft Windows App** (zdarma, RD Gateway, vícero Entra účtů) a na Windows vestavěný `mstsc`/ActiveX, ne vlastní RDP stack.\[28\]

### 3. SSH

| Oblast | Požadavek |
|---|---|
| Výměna klíčů | curve25519-sha256; volitelně post-kvantová mlkem768x25519-sha256\[31\]\[32\] |
| Šifry | chacha20-poly1305@openssh.com, AES-GCM, AES-CTR\[32\]\[33\] |
| MAC | HMAC-SHA2 (etm) |
| Klíče | ssh-ed25519 primárně; rsa-sha2-256/512 pro starší servery (Synology, staré Pi)\[34\] |
| Agent | OpenSSH agent (na Windows Pageant/OpenSSH agent) — fáze 2 |
| Host key | TOFU jako `known_hosts`, zobrazit SHA256 fingerprint, tvrdé varování při změně\[35\] |
| Tunel | Local port forward na `127.0.0.1:5900` Macu pro VNC přes SSH |
| Terminál | xterm-256color, UTF-8, resize (SIGWINCH), myš, OSC 52 schránka |

Pozor na interakci SSH tunelu s Apple SRP (viz Key Findings bod 5): SSH server může dva zápisy klienta sloučit do jednoho — proto typový bajt a SRP zprávu posílat vždy jedním zápisem.\[4\]

### 4. Knihovny

| Knihovna | Jazyk | Licence | Poslední verze / stav | iPadOS | Windows | Apple auth |
|---|---|---|---|---|---|---|
| FreeRDP | C | Apache-2.0 | 3.35.0 (18. 12. 2026) | Ano (iOS klient obnoven 3.28.0) | Ano | — |
| IronRDP | Rust | MIT/Apache-2.0 | ironrdp 0.17.0 (2026) | Přes Rust FFI | Ano, .NET bindingy | — |
| MS RDP ActiveX (mstscax) | COM | Součást Windows | Součást OS | Ne | Ano | — |
| LibVNCClient | C | GPL-2.0+ | Tag 0.9.15 (12/2024), fixy 2026 jen master | Ano | Ano | Typ 30; 33/35/36 v PR #698 |
| TigerVNC | C++ | GPL-2.0 | 1.16.2 (26. 3. 2026) | Ne (jen viewer desktop) | Ano | Typ 30, bez fit-to-window škálování (vaše zkušenost) |
| noVNC | JS | MPL-2.0 | — (neověřeno) | Web | Web | Neověřeno |
| RoyalVNCKit | Swift | MIT | 1.1.0, archivováno 5. 10. 2026 | Ano (UIView rozpracovaný) | Ano | Typ 30 |
| v-fil/royalvnc | Swift | MIT | Udržovaný fork | Ano | Ano | Typ 30 + Apple kódování 1011/1001 |
| Marionette balíčky | Swift | Apache-2.0 (kromě SwiftVNCClient = GPL) | 12/2026, v1.0.2 | Ano (iPadOS 26+) | Ne | 30/33/36 + High Performance |
| vnc-rs (fork michael-eddy) | Rust | Neověřeno | PR #1 (10/2026) | Ano (pure Rust) | Ano | Typ 30 |
| VncSharpCore (mRemoteNG) | C# | Neověřeno (GPL-kompatibilní) | PR #12 (stav merge neověřen) | Ne | Ano | 30/33/36 |
| libssh2 | C | BSD-3 | Neověřeno | Ano | Ano | — |
| libssh | C | LGPL-2.1 | Neověřeno | Ano | Ano | — |
| SwiftNIO SSH | Swift | Apache-2.0 | 0.15.5 (dle forku Citadel) | Ano | Omezeně | —\[31\] |
| Citadel | Swift | Neověřeno (MIT dle repozitáře, neověřeno) | 0.9.x, aktivní forky | Ano | Ne | —\[36\]\[37\] |
| russh | Rust | Apache-2.0 | 0.66.0 (Q4 2026) | Ano | Ano | —\[34\]\[38\] |
| SwiftTerm | Swift | MIT | 1.99.5 (12/2026) | Ano | Ne | —\[39\]\[40\] |
| xterm.js | JS/TS | MIT | Neověřeno | WebView | WebView2 | — |

Poznámky:
- SwiftNIO SSH podporuje jen moderní primitiva (Ed25519, ECDSA P-256/384/521, AES-GCM, x25519) — RSA klíče pro starší servery doplňuje až Citadel.\[33\]
- russh vyžaduje crypto backend (aws-lc-rs nebo ring); měl v roce 2026 bezpečnostní advisory v agent/Pageant části (GHSA-4wc5-f2rc-q74m) — držet aktuální verzi.\[41\]\[42\]
- **Licence a App Store:** pro osobní použití s vlastním podpisem je GPL bez problému. Při zveřejnění zdrojů musí GPL část (LibVNCClient, TigerVNC, SwiftVNCClient z Marionette) zůstat GPL.\[43\] Distribuce GPL kódu přes App Store je dlouhodobě sporná kvůli podmínkám App Store: po upozornění vývojáře VLC Rémiho Denise-Courmonta (20. 10. 2010) Apple 7. 1. 2011 stáhl VLC pro iOS a VideoLAN pak kvůli kompatibilitě s App Store přelicencoval jádro VLC z GPLv2 na LGPLv2.1. MIT/Apache knihovny (IronRDP, FreeRDP, russh, SwiftTerm, RoyalVNCKit, Apache balíčky Marionette) žádné takové omezení nemají. Doporučení: jádro psát pod MIT/Apache a GPL kód nekopírovat, jen jej číst jako dokumentaci protokolu (dokumentace Marionette je sama psaná tak, že cituje zdroje s licencemi).\[4\]

### 5. Architektura: porovnání

| Varianta | Výkon framebufferu | Náročnost pro 1 vývojáře + Claude Code | Vyspělost na iPadu | Testovatelnost na Macu | Hodnocení |
|---|---|---|---|---|---|
| (a) SwiftUI iPad + WPF/WinUI Windows | Nejlepší | Vysoká (2× protokol) | Nejlepší | Dobrá (Swift), Windows jen CI/VM | 3/5 |
| (b) Rust jádro + nativní UI (UniFFI/C ABI) | Nejlepší | Střední (1× protokol, 2× UI) | Velmi dobrá | Výborná (`cargo test` proti vlastnímu Macu) | **5/5** |
| (c) Flutter + Rust | Dobrý (texture) | Nižší (1× UI) | Dobrá; vstup z klávesnice/pointer lock potřebuje nativní kód | Dobrá | 4/5 (záloha) |
| (d) Tauri 2 vč. iOS | Slabší (canvas přes IPC/WebView) | Nízká pro webaře | Mladá | Dobrá | 2/5 |
| (e) .NET MAUI / Avalonia | Střední | Střední | Slabší | Střední | 2/5 |
| (f) Kotlin Multiplatform | Dobrý (Compose) | Střední, Kotlin nový | Mladší na iOS | Střední | 2/5 |

**Doporučení: (b).** Důvody:
- Nejrizikovější a nejhůř zdokumentovaná část (Apple SRP, record vrstva, Apple kódování) se napíše **jednou** v Rustu a otestuje se přímo na vašem MacBooku M5 proti `screensharingd` na jiném Macu nebo na vlastním stroji (Marionette testuje proti macOS 27 VM v Apple Virtualization — totéž zvládnete lokálně).\[4\]
- Rust má zralé MIT/Apache knihovny pro všechny tři protokoly (vlastní RFB nad forkem vnc-rs, IronRDP, russh) a Claude Code v Rustu generuje dobře testovatelný kód; striktní typový systém kompenzuje vaši nezkušenost s nativním vývojem.
- UI zůstává nativní: na iPadu UIKit view s Metalem (hardwarová klávesnice přes `pressesBegan`, `prefersPointerLocked`, Keychain/Face ID), na Windows **WPF (.NET)** — protože WPF umí hostovat ActiveX (mstscax) přes WindowsFormsHost, a firemní RDP tak na Windows dostanete „zadarmo“ se vším, co řeší OS (NLA, Kerberos, smart card, RD Gateway). WinUI 3 hostování ActiveX nemá (neověřeno v tomto výzkumu — ověřit v etapě 0).
- Bindingy: UniFFI pro Swift je oficiální; pro C# lze použít komunitní generátor nebo ruční C ABI + P/Invoke (jednodušší a pro Claude Code dobře zvládnutelné).

**Záložní varianta: (c) Flutter + Rust** (flutter_rust_bridge), pokud se ukáže, že dvě nativní UI jsou na jednoho člověka moc. Nativní kanály pro klávesnici a pointer lock budou potřeba i tak.

**Pragmatická „varianta 0“:** na iPadu forknout Marionette (GPL-3.0, pro osobní použití v pořádku) a přidat jen to, co chybí (RDP přes IronRDP), a na Windows vyvíjet jen Windows aplikaci. Je to nejrychlejší cesta k použitelnému iPadu, ale celý projekt pak bude GPL a dvojí implementace Apple protokolu zůstane.

### 6. iPadOS specifika

| Oblast | Co lze | Co nelze / riziko |
|---|---|---|
| Běh na pozadí | Krátké dokončení úlohy po přechodu do pozadí | Trvalé VNC/RDP/SSH spojení na pozadí ne; nutný rychlý reconnect a obnova sezení |
| Místní síť | `NSLocalNetworkUsageDescription`, Bonjour `_rfb._tcp`, `_ssh._tcp` | Bez souhlasu uživatele spojení na LAN selže |
| Hardwarová klávesnice | `pressesBegan/Ended` (všechny key-down/up), `UIKeyCommand`, `wantsPriorityOverSystemBehavior` | Cmd+Tab, Cmd+Space a systémové zkratky iPadOS zachytit nelze; řešení = přemapování (např. Option+Tab → Cmd+Tab na Macu)\[44\]\[45\]\[46\] |
| Ukazatel / trackpad | `UIPointerInteraction`, `GCMouse` relativní pohyb | `prefersPointerLocked` je jen preference; zámek funguje jen pro aktivní aplikaci na celé obrazovce a systém jej může uvolnit\[47\]\[48\]\[49\] |
| Apple Pencil | Tap/drag jako myš, hover na podporovaných iPadech | Tlak do VNC nepřenesete |
| Externí displej / Stage Manager | Okno libovolné velikosti → dynamické škálování / SetServerScaling | Pointer lock v okně Stage Manageru nespolehlivý |
| Keychain + Face ID | `kSecAttrAccessibleWhenUnlockedThisDeviceOnly` + `LAContext` / access control `.biometryCurrentSet` | Bez paid účtu nefunguje iCloud Keychain sync (není potřeba) |

Ověřené z primárních zdrojů: WWDC20 (10109) popisuje `pressesBegan/pressesEnded` pro všechny key-down/up a `UIKeyCommand`; WWDC20 (10617) popisuje `prefersPointerLocked` a `GCMouse`/`GCKeyboard`.\[46\]\[49\] Otevřené projekty z roku 2026 (opendisplay PR #316) potvrzují, že „Original Command-Tab / Command-Space remain iPadOS shortcuts; this is not system-wide keyboard capture“.\[45\]

### 7. Windows specifika

| Oblast | Řešení |
|---|---|
| Podpis a SmartScreen | Pro osobní použití: nepodepsané EXE + „Přesto spustit“, nebo MSIX se self-signed certifikátem v „Důvěryhodné osoby“ |
| Azure Artifact Signing | Basic 9,99 USD/měsíc (5 000 podpisů), Premium 99,99 USD/měsíc (100 000), nad kvótu 0,005 USD/podpis; dle Microsoft Learn „Individual developers are currently limited to the USA and Canada.“ → pro vás v ČR nedostupné |
| OV certifikát | 150–300 USD/rok dle Microsoft Learn („Typically $150–300/year depending on the CA and certificate tier“), ceníky CA mohou být vyšší (DigiCert OV 696 USD/rok s vlastním tokenem/HSM); celosvětově, klíč v HSM/cloudu |
| EV certifikát | 400+ USD/rok; od srpna 2024 Microsoft Trusted Root Program odstranil EV OID a „all Code Signing certificates will be treated equally“ — žádný okamžitý SmartScreen bypass |
| Open source | SignPath Foundation zdarma; Microsoft Store (MSIX) zdarma, Store podepisuje sám |
| winget | Vyžaduje veřejný manifest; pro osobní použití zbytečné |
| Hesla | Credential Manager (`CredWrite`) nebo DPAPI (`ProtectedData`, scope CurrentUser) |
| Zachytávání kláves | Low-level hook `WH_KEYBOARD_LL` při fokusu (Win, Alt+Tab); Ctrl+Alt+Del zachytit nelze (SAS) |
| Ctrl/Cmd | Volitelné mapování: Windows Ctrl → Mac Cmd, Win → Mac Option/Ctrl; přepínač v profilu |
| DPI | Per-Monitor V2 awareness; škálovat framebuffer v pixelech zařízení |

### 8. Distribuce a podpis (Apple + build Windows z Macu)

| Položka | Hodnota |
|---|---|
| Apple Developer Program | 99 USD/rok\[50\] |
| Bezplatný Apple ID (Personal Team) | Profil platí 7 dní, max. 3 zařízení, 10 App ID/týden, bez TestFlightu\[51\]\[52\] |
| Placený účet, vývojový profil | Až 12 měsíců\[51\] |
| TestFlight | Build platí 90 dní; až 100 interních a 10 000 externích testerů\[51\] |
| Xcode / minimální OS | Marionette vyžaduje Xcode 27.1+ a iOS/iPadOS 26+; pro nový projekt cílit iPadOS 26+ |
| GitHub Actions Windows | `windows-2025`, `windows-2022`, `windows-11-arm`; veřejné repo zdarma a bez limitu (4 vCPU) |
| `windows-11-arm` v privátním repu | Od 29. 1. 2026 (changelog GitHubu: „In private repositories, these runners have two vCPUs“); 0,010 USD/min, stejně jako Windows 2-core x64 po snížení z 0,016 USD k 1. 1. 2026 |
| VM na Apple Silicon | Parallels (autorizováno Microsoftem), VMware Fusion (zdarma), UTM (zdarma, jen softwarová grafika) |
| Windows ARM | x64 aplikace běží přes emulaci Prism; licence Windows nutná pro aktivaci |

Doporučení: **pro iPad stačí na začátek bezplatný Apple ID** (jediný uživatel = vy), ale 7denní expirace je otravná — jakmile aplikaci denně používáte, 99 USD/rok se vyplatí (roční profil, TestFlight).\[53\]\[54\] Windows build: CI na GitHub Actions `windows-2025` (x64) + `windows-11-arm`, ruční testy ve VMware Fusion nebo Parallels s Windows 11 ARM; finální ověření na skutečném Windows PC v práci.

### 9. Bezpečnost

- **Co je šifrované u Apple:** typ 30 šifruje jen přihlašovací údaje (AES-128-ECB) a server neautentizuje; u klasických klientů je zbytek sezení nešifrovaný. Sezení 003.889 s Apple rozšířeními (33/36) má šifrovanou record vrstvu a SRP poskytuje vzájemné ověření hesla (Mac dokazuje, že zná verifier). Pozor: kdo odpoví `003.008`, dostane plain RFB bez šifry.\[4\]\[8\]
- **Doporučení:** výchozí transport pro VNC = **SSH tunel nebo VPN**; Remote Login na Macu zapnout, Screen Sharing omezit na LAN/VPN; typ 30 jen s varováním.
- **Úložiště tajemství:** iPad Keychain (ThisDeviceOnly + biometrie), Windows Credential Manager/DPAPI. Hesla nikdy v plain textu v profilech ani v logu. SSH privátní klíče generovat na zařízení (ed25519), export jen šifrovaně.
- **TOFU:** RDP certifikáty, SSH host klíče i RSA host klíč Macu u typu 33 (ai-remote-computer používá `rsa-pin=sha256:<digest>`; okou issue uvádí „Native RSA key persistence/pinning is not proven“) pinovat při prvním spojení a při změně blokovat s jasným dialogem.\[5\]\[55\]
- **Aktuálnost Macu:** aplikace by měla v dokumentaci a při prvním připojení upozornit, že Mac musí mít minimálně macOS 26.6.1 / 15.7.9 / 14.8.9 kvůli CVE-2026-65400.\[56\]
- **Firemní systémy:** připojování vlastním, neauditovaným klientem na firemní Windows a servery je typicky v rozporu s firemní bezpečnostní politikou (správa koncových bodů, DLP, Conditional Access). Před nasazením si vyžádejte písemný souhlas firemní bezpečnosti; do té doby používejte oficiální Windows App / mstsc. V PRD: firemní RDP jako samostatná, volitelná etapa podmíněná souhlasem.

### 10. Hotová řešení: vyplatí se vlastní vývoj?

| Produkt | Cena | iPad | Windows | VNC | RDP | SSH | Apple login (účet macOS) |
|---|---|---|---|---|---|---|---|
| Royal TS 26.0 / TSX | Free Edition (2 otevřené záložky); Desktop Individual 79 USD/rok nebo 349 USD perpetual | Jen Royal TSi (0,99 USD, prohlížeč dokumentů) | Ano | RoyalVNC (nový) | FreeRDP i MS | Ano | **Ano** (typy neuvedeny)\[3\]\[57\]\[58\] |
| Marionette | Zdarma, GPL-3.0 | Ano (iPadOS 26+) | Ne | Apple + libovolné VNC | Ne | SSH tunel, SFTP | **Ano** (30/33/36 + High Performance) |
| Jump Desktop | iPad 14,99 USD jednorázově; Teams od 7,49 USD/uživatel/měsíc | Ano | Ano | Ano | Ano | Ne | Neověřeno\[59\]\[60\] |
| Screens 5 | 4,99 USD/měs., 29,99 USD/rok, 249,99 USD lifetime | Ano | **Ne** (jen Apple platformy) | Ano | Ne | SSH tunel | Neověřeno\[61\]\[62\] |
| Microsoft Windows App | Zdarma | Ano | Ano | Ne | Ano | Ne | —\[28\] |
| mRemoteNG | Zdarma (open source) | Ne | Ano | Ano | Ano | Ano | Rozpracováno (PR #12, stav neověřen) |
| RustDesk | Zdarma / self-host | Ano | Ano | Ne (vlastní protokol) | Ne | Ne | — |
| Remmina | Zdarma | Ne (Linux) | Ne | Ano | Ano | Ano | Neověřeno |
| Devolutions RDM | Free edice + placené (ceny neověřeny) | Ano | Ano | Ano | Ano | Ano | Neověřeno |

Royal TS 26.0 je pro vaši Windows potřebu nejbližší hotové řešení: release notes uvádějí „ARD authentication support“, „ARD screen selection support“, „ARD drag'n'drop file transfer“ a „ARD dynamic resolution“;\[1\] blog Royal Apps z 8. 6. 2026 říká „You can now authenticate using a macOS user account instead of relying on a separate VNC password“ a že klasické VNC heslo vůči macOS už v novém pluginu nepodporují.\[1\]\[3\] **Neověřeno** zůstává, zda verze 26 na Windows umí fit-to-window škálování Retina plochy (starší dokumentace r2021/r2023 měla „Stretch (keep aspect ratio)“) a které Apple typy (30/33/36) používá.\[63\] Free Edition v26 už není „Lite s 10 připojeními“ — nově je bez limitu uložených připojení, ale jen se 2 otevřenými záložkami a 1 dokumentem; cena Single User podle třetí strany od 65 EUR.\[64\]\[65\]\[66\]

**Verdikt:** pokud Royal TS 26 Free na Windows škáluje do okna a Marionette (nebo Jump) na iPadu vyhoví, vlastní vývoj se nevyplatí — náklady jsou desítky až stovky hodin. Vyplatí se jen, pokud chcete (1) jednu aplikaci se sjednocenými profily a klíči na obou platformách, (2) projekt na učení nativního vývoje s Claude Code, nebo (3) funkce, které nikdo nemá (např. SSH tunel s Apple SRP na Windows bez předplatného).

## Recommendations

### Rozhodnutí

1. **Etapa 0 před psaním PRD (1–2 večery):** nainstalovat Royal TS 26.0 Free na Windows a Marionette (TestFlight) na iPad; otestovat přihlášení účtem macOS a škálování 5K/Retina plochy do okna. Zároveň zachytit log Macu (`log show --predicate 'process == "screensharingd"'`), který ukáže, jaký typ klient použil.\[4\]
2. Pokud stavíte: **architektura (b)** — Rust jádro `rc-core` (crates `rc-rfb`, `rc-rdp` nad IronRDP, `rc-ssh` nad russh), C ABI/UniFFI, iPad UI v SwiftUI + UIKit/Metal, Windows UI ve WPF (.NET 8+), RDP na Windows přes mstscax ActiveX.
3. **Scope MVP:** jen domácí cíle (Macy, Linux, Pi, Synology přes SSH). Firemní RDP až po souhlasu bezpečnosti a jako poslední etapa; do té doby oficiální klienti Microsoftu.

### Tabulka technických požadavků (pro PRD)

| ID | Oblast | Požadavek | Priorita |
|---|---|---|---|
| R-VNC-01 | RFB | Banner 003.889 + fallback 003.008 | MVP |
| R-VNC-02 | Auth | Typ 36 SRP-6a/SHA-512/RFC 5054 4096/PBKDF2 | MVP |
| R-VNC-03 | Auth | Typ 33 RSA + SRP, pinning RSA klíče | MVP+1 |
| R-VNC-04 | Auth | Typ 30 jen opt-in, s varováním | MVP |
| R-VNC-05 | Auth | Typ 2 VNC heslo (Linux, Pi) | MVP |
| R-VNC-06 | Auth | Žádný auto-fallback na 30 po selhání SRP | MVP |
| R-VNC-07 | Síť | Typový bajt + SRP zpráva 1 jedním zápisem | MVP |
| R-VNC-08 | Kódování | Raw, CopyRect, Zlib, ZRLE, Tight | MVP |
| R-VNC-09 | Kódování | Apple 1011/1001 | MVP+1 |
| R-VNC-10 | Zobrazení | Fit-to-window se zachováním poměru stran, 1:1, zoom | MVP |
| R-VNC-11 | Zobrazení | SetServerScaling | MVP+1 |
| R-VNC-12 | Schránka | Text oběma směry (RFB + Apple) | MVP+1 |
| R-VNC-13 | Monitory | Výběr displeje | MVP+2 |
| R-VNC-14 | Výkon | High Performance (SRTP) | Mimo MVP |
| R-SSH-01 | SSH | ed25519, curve25519, chacha20-poly1305, TOFU | MVP |
| R-SSH-02 | SSH | Local forward pro VNC přes SSH | MVP |
| R-SSH-03 | Terminál | xterm-256color, UTF-8, resize | MVP+1 |
| R-SSH-04 | SSH | Agent / Pageant | MVP+2 |
| R-RDP-01 | RDP Win | mstscax: NLA, Kerberos, RD Gateway | MVP+2 |
| R-RDP-02 | RDP iPad | IronRDP: NLA/CredSSP, TLS, GFX/H.264 | MVP+3 |
| R-SEC-01 | Tajemství | Keychain + Face ID / Credential Manager + DPAPI | MVP |
| R-SEC-02 | Logování | Žádná hesla ani klíče v logu | MVP |
| R-IN-01 | Vstup iPad | `pressesBegan`, mapování modifikátorů, pointer lock | MVP |
| R-IN-02 | Vstup Win | `WH_KEYBOARD_LL`, Ctrl↔Cmd mapování | MVP |
| R-NET-01 | iPad | Local Network permission + Bonjour discovery | MVP |

### Etapy MVP (od nejrizikovějšího)

**E1 — Rust jádro: Apple přihlášení + první snímek (CLI na Macu)**
- `rc-rfb` CLI: `rc-vnc connect --host mac.local --user X` → přihlásí se typem 36 (pak 33), stáhne první framebuffer a uloží PNG.
- Akceptace:
  - Přihlášení proti macOS 26.6.1+ i macOS 27 uspěje do **≤ 2 s** na LAN (SRP sám ~0,9 s).
  - Špatné heslo → chybová hláška do ≤ 3 s, žádný fallback na typ 30; log Macu ukazuje `Type: SRP` nebo `RSA-SRP`.
  - 100 po sobě jdoucích připojení bez jediného „SRP invalid step“ v logu Macu (test jednoho zápisu, i přes SSH tunel).
  - Unit testy SRP proti známým vektorům (k, u, M1, M2, x); fuzzing parseru zpráv (`cargo fuzz`) 1 hodinu bez pádu.

**E2 — Windows viewer (WPF) se škálováním**
- Akceptace:
  - Plocha 5120 × 2880 se zobrazí ve fit-to-window v okně 1920 × 1080 se zachováním poměru stran a bez scrollbarů; změna velikosti okna překreslí do ≤ 100 ms.
  - Na LAN (Wi-Fi 6/gigabit) **≥ 30 fps** při posouvání okna v Safari; latence klávesa→zobrazení **≤ 100 ms** (měřeno videem 240 fps).
  - CPU klienta ≤ 25 % na referenčním PC při statické ploše ≤ 3 %.
  - Ctrl+C/V v aplikaci na Macu funguje s mapováním Ctrl→Cmd; Win+Tab, Alt+Tab se posílají Macu, když má okno fokus.
  - Heslo uloženo v Credential Manageru; v profilu ani v logu se nevyskytuje (grep test).

**E3 — iPad viewer (SwiftUI + Metal)**
- Akceptace:
  - Stejné metriky jako E2 (≥ 30 fps, ≤ 100 ms) na iPadu s M-čipem; 120Hz ProMotion nesmí způsobit trhání.
  - Hardwarová klávesnice: všechny písmenné klávesy a Cmd/Option/Ctrl/Shift kombinace kromě systémových zkratek iPadOS fungují; Option+Tab → Cmd+Tab na Macu.
  - Pointer lock v režimu celé obrazovky; po návratu z jiné aplikace se obnoví do ≤ 1 s.
  - Po návratu z pozadí automatický reconnect do ≤ 3 s s Face ID odemčením Keychainu.

**E4 — SSH (terminál + tunel pro VNC)**
- Akceptace: přihlášení ed25519 klíčem na Linux, Raspberry Pi a Synology; změněný host klíč zablokuje spojení; VNC přes SSH tunel na Mac projde testy E1; terminál projde `vttest` základní sadu a `htop`, `vim`, `tmux` se vykreslují správně (SwiftTerm na iPadu, xterm.js ve WebView2 na Windows).

**E5 — Ostatní VNC cíle**
- Akceptace: TigerVNC/wayvnc na Linuxu a Pi s VNC heslem nebo VeNCrypt; kódování Tight/ZRLE ověřena na 1920 × 1080 ≥ 30 fps.

**E6 — RDP (podmíněno souhlasem firemní bezpečnosti)**
- Windows: mstscax ActiveX ve WPF — akceptace: připojení s NLA + Kerberos přes VPN a přes RD Gateway, dynamické rozlišení při změně okna.
- iPad: IronRDP — akceptace: NLA/CredSSP na domácí Windows VM; firemní Kerberos jen pokud je KDC dostupné přes VPN; jinak doporučit Windows App.

## Caveats

- **Nezdokumentovaný protokol:** veškeré informace o typech 33/35/36, record vrstvě a High Performance pocházejí z reverse engineeringu (Marionette, remotex, LibVNC #696, PR do mRemoteNG a ai-remote-computer) z let 2025–2026. Apple je může kdykoli změnit aktualizací — po CVE-2026-65400 je pravděpodobné další zpřísnění. Do PRD patří regresní testy proti každé nové verzi macOS.
- **Neověřeno v tomto výzkumu:** škálování Royal TS 26 na Windows; podpora Apple přihlášení v Jump Desktop a Screens 5; ceny Devolutions RDM; licence vnc-rs forku, VncSharpCore a Citadel; chování FileVault, spánku a headless Macu; zvuk ve Screen Sharing; hostování ActiveX ve WinUI 3; omezení běhu na pozadí v iPadOS 26 v detailu. Vše ověřit v etapě 0.
- **Konflikty zdrojů:** u Royal TS uvádějí starší zdroje „Lite“ s 10 připojeními a 49 EUR, oficiální FAQ pro v26 uvádí 2 otevřené záložky; přednost má oficiální FAQ.\[66\]\[67\]\[68\]\[69\] Ceny GitHub Actions minut jsou z třetí strany. Některé zprávy o CVE-2026-65400 (např. vydání macOS 27 s opravou 14. 9. 2026) pocházejí ze sekundárních zdrojů.\[12\]
- **Odhady výkonu** (≥ 30 fps, ≤ 100 ms) jsou cílové hodnoty pro PRD, ne naměřené výsledky; reálně je limituje šířka pásma klasických RFB kódování při 5K ploše — proto je SetServerScaling nebo Apple kódování v MVP+1.
- **Právní a firemní rámec:** osobní použití GPL kódu je v pořádku, zveřejnění v App Store s GPL kódem je rizikové; připojování na firemní systémy vlastním klientem bez schválení může porušit interní předpisy bez ohledu na technickou kvalitu aplikace.

## Sources

1. [Royal TS Release Notes](https://community.royalapps.com/t/royal-ts-release-notes/2209)
2. [UTM on X: "We are launching a brand new app. It is 100% free and open source with no ads, no subscriptions, no upsell or unlocks. Marionette is a modern VNC and screen sharing app for iPhone, iPad, and native Duo support." / X](https://x.com/UTMapp/status/2129359820654563531)
3. [Royal TS V26: A Closer Look at the New RoyalVNC Plugin](https://royalapps.com/blog/royal-ts-v26-a-closer-look-at-the-new-royalvnc-plugin)
4. [Marionette/Docs/protocol/apple-screen-sharing.md at main · TuringSoftware/Marionette](https://github.com/TuringSoftware/Marionette/blob/main/Docs/protocol/apple-screen-sharing.md)
5. [Add Apple's RSA and SRP logins for macOS Screen Sharing by hongkongkiwi · Pull Request #17 · hongkongkiwi-ai-lab/ai-remote-computer · GitHub](https://github.com/hongkongkiwi-ai-lab/ai-remote-computer/pull/17)
6. [Track cryptography FFDH removal (ARD/DH auth in rfb.py) · Issue #388 · sibson/vncdotool · GitHub](https://github.com/sibson/vncdotool/issues/388)
7. [Add macOS Screen Sharing logins (security types 30, 33 and 36) by hulucc · Pull Request #12 · mRemoteNG/VncSharpCore · GitHub](https://github.com/mRemoteNG/VncSharpCore/pull/12)
8. [Feat/ard auth by michael-eddy · Pull Request #1 · michael-eddy/vnc-rs · GitHub](https://github.com/michael-eddy/vnc-rs/pull/1)
9. [Resecurity](https://www.resecurity.com/blog/article/cve-2026-65400-macos-screen-sharing-authentication-bypass-under-active-exploitation)
10. [Critical macOS Screen Sharing Authentication Bypass — Under Active Exploitation (CVE-2026-65400)](https://www.tanium.com/blog/guardian-critical-macos-screen-sharing-authentication-bypass-cve-2026-65400)
11. [Critical macOS Screen Sharing flaw gives attackers remote root access — CISA bumps bug to 9.8 severity following active Monero cryptojacking attacks](https://www.tomshardware.com/tech-industry/cyber-security/macos-screen-sharing-flaw-exploited-to-root-macs-and-plant-monero-miners)
12. [macOS Screen Sharing CVE-2026-65400: Exploited Auth Bypass](https://erroneo.us/security/briefs/macos-screen-sharing-auth-bypass-cve-2026-65400/)
13. [From Screen Share to Root Access: Breaking Down CVE-2026-43760 and CVE-2026-65400 on macOS](https://www.huntress.com/blog/macos-screen-sharing-rce-patched)
14. [GitHub - royalapplications/royalvnc: A modern, high performance implementation of the VNC/RFB protocol written in Swift. · GitHub](https://github.com/royalapplications/royalvnc)
15. [RoyalVNCKit](https://swiftpackageindex.com/royalapplications/royalvnc)
16. [GitHub - v-fil/royalvnc: A modern, high performance implementation of the VNC/RFB protocol written in Swift. · GitHub](https://github.com/v-fil/royalvnc)
17. [\[Feature\] Apple Screen Sharing High Performance · Issue #696 · LibVNC/libvncserver · GitHub](https://github.com/LibVNC/libvncserver/issues/696)
18. [LibVNCServer: embedding a VNC server in your own C program](https://vnc.com/libvncserver/)
19. [GitHub - LibVNC/libvncserver: LibVNCServer/LibVNCClient are cross-platform C libraries that allow you to easily implement VNC server or client functionality in your program. · GitHub](https://github.com/LibVNC/libvncserver)
20. [3.28.0 release](https://www.freerdp.com/2026/07/06/3_28_0-release)
21. [3.35.0 release](https://www.freerdp.com/2026/12/18/3_35_0-release)
22. [ironrdp - crates.io: Rust Package Registry](https://crates.io/crates/ironrdp)
23. [IronRDP/README.md at master · Devolutions/IronRDP · GitHub](https://github.com/Devolutions/IronRDP/blob/master/README.md)
24. [IronRDP - Rust implementation of Microsoft RDP - Hysen Labs](https://hysenlabs.com/en/projects/devolutions-ironrdp)
25. [Disable NTLM Active Directory-Wide: 5 Safe Steps](https://srvscripts.com/guides/disable-ntlm-active-directory/)
26. [NTLM Disabled by Default: How to Find Your NTLM Dependencies](https://i3solutions.com/answers/ntlm-disabled-by-default/)
27. [Server 2025 NTLM: What's Changing and What to Do Now](https://microsoftsoftwareswap.com/blogs/blog/ntlm-windows-server-2025)
28. [Windows App Mobile App - App Store](https://apps.apple.com/us/app/windows-app-mobile/id714464092)
29. [Compare Windows App features across platforms and devices - Windows App](https://learn.microsoft.com/en-us/windows-app/compare-platforms-features)
30. [Windows App: the single client for Azure Virtual Desktop and Windows 365](https://www.m365.fm/community/u/mirko-p/blog/windows-app-the-single-client-for-azure-virtual-desktop-and-windows-365/)
31. [GitHub - jhancock1975/Citadel: Citadel, the Swift SSH client and server framework, on swift-crypto 5 and current SwiftNIO SSH, with post-quantum key exchange. Used by Pockterm. · GitHub](https://github.com/jhancock1975/Citadel)
32. [GitHub - scryer-media/russh: Rust SSH client & server library · GitHub](https://github.com/scryer-media/russh)
33. [GitHub - SuperPartnerDev/swift-nio-ssh · GitHub](https://github.com/SuperPartnerDev/swift-nio-ssh)
34. [russh - crates.io: Rust Package Registry](https://crates.io/crates/russh/0.63.3)
35. [GitHub - bgdugugu-dot/SSHTerm · GitHub](https://github.com/bgdugugu-dot/SSHTerm)
36. [GitHub - orlandos-nl/Citadel: SSH Client & Server framework in Swift · GitHub](https://github.com/orlandos-nl/Citadel)
37. [Releases · orlandos-nl/Citadel · GitHub](https://github.com/orlandos-nl/Citadel/releases)
38. [Run cryptography on AWS-LC and add ssh-mldsa44-ed25519 keys by NZBMan · Pull Request #1 · scryer-media/russh · GitHub](https://github.com/scryer-media/russh/pull/1)
39. [chore(deps): bump github.com/migueldeicaza/swiftterm from 1.99.2 to 1.99.5 by dependabot\[bot\] · Pull Request #75 · ervinpopescu/shh · GitHub](https://github.com/ervinpopescu/shh/pull/75)
40. [SwiftTerm Review: Terminal Emulator Library](https://openappscout.com/apps/swiftterm/)
41. [russh - crates.io Package Security Analysis - Socket](https://socket.dev/cargo/package/russh)
42. [russh changelog and release notes](https://packagetrack.dev/cargo/russh)
43. [GitHub - TuringSoftware/Marionette: VNC and screen sharing for iOS · GitHub](https://github.com/TuringSoftware/Marionette)
44. [\[Feature\]: Full hardware keyboard support in Orca Mobile on iPad and iPhone · Issue #28524 · stablyai/orca · GitHub](https://github.com/stablyai/orca/issues/28524)
45. [feat(input): add iPad hardware keyboard and trackpad control by Trash-guy-coder · Pull Request #316 · peetzweg/opendisplay · GitHub](https://github.com/peetzweg/opendisplay/pull/316)
46. [Support hardware keyboards in your app - WWDC20 - Videos - Apple Developer](https://developer.apple.com/videos/play/wwdc2020/10109/)
47. [\[T16\]\[P0\] Implement iOS/iPadOS keyboard, relative mouse capture and landscape controller · Issue #17 · Gourav1100/openps-rs · GitHub](https://github.com/Gourav1100/openps-rs/issues/17)
48. [Keep the pointer lock across app switches; build 6 by mattonik · Pull Request #25 · mattonik/mouselook · GitHub](https://github.com/mattonik/mouselook/pull/25)
49. [Bring keyboard and mouse gaming to iPad - WWDC20 - Videos - Apple Developer](https://developer.apple.com/videos/play/wwdc2020/10617/)
50. [Apple Developer Program: Free vs. Paid Explained](https://bitrig.com/blog/apple-developer-program-free-vs-paid)
51. [Install your own app on iPhone without the App Store](https://devoria.fr/en/blog/install-your-own-app-on-iphone-without-app-store)
52. [Test an iOS app on a device without the Apple Developer Program or jailbreak](https://codemia.io/knowledge-hub/path/test_ios_app_on_device_without_apple_developer_program_or_jailbreak)
53. [Run an Xcode app on your iPhone with a free Apple ID: Borel](https://borel.one/blog/run-xcode-app-on-iphone)
54. [Free Apple Developer Account: What It Can and Can't Do — BetaDrop](https://betadrop.app/free-apple-developer-account/)
55. [feat: implement bounded apple rsa-srp vnc engine · Issue #36706 · okou-ai/okou · GitHub](https://github.com/okou-ai/okou/issues/36706)
56. [CVE-2026-65400: root without a password on macOS](https://hard2bit.com/en/blog/macos-screen-sharing-cve-2026-65400-root-without-credentials/)
57. [Best Remote Connection Managers for Sysadmins in 2026 (SSH, RDP, VNC)](https://thebackroomtech.com/best-remote-connection-managers-sysadmins-ssh-rdp-vnc/)
58. [apps.apple.com](https://apps.apple.com/app/id1044634677)
59. [Jump Desktop Review (2026): Pricing, Pros & Cons](https://www.itechguides.com/products/jump-desktop/)
60. [Best Remote Desktop for iPad 2026 - Remio Remote Desktop](https://remio.net/blog/best-remote-desktop-ipad)
61. [Screens 5 Pricing - Edovia Support](https://help.edovia.com/en/screens-5/faq/s5-pricing)
62. [Screens for Mac (2026) — Review & Install — Bundl.run](https://bundl.run/apps/screens)
63. [VNC (Integrated)](https://docs.royalapps.com/r2021/royalts/reference/connections/vnc.html)
64. [Royal Apps](https://www.royalapps.com/ts/win/features-new)
65. [docs(website): Royal TS's free edition and price of today by adramelech · Pull Request #491 · adramelech/MyXterm · GitHub](https://github.com/adramelech/MyXterm/pull/491)
66. [Licensing FAQs - Knowledge Base - Royal Apps](https://community.royalapps.com/t/licensing-faqs/213)
67. [Royal TS license key? Free alternative, no limits](https://myxterm.org/royal-ts-license-key)
68. [Royal TS - Alagas Network](https://www.alagas.net/royalapps/royal-ts/)
69. [Royal TSX: SSH, RDP and VNC for a homelab in…](https://www.thinkdifferent.blog/blog/royal-tsx-homelab-review/)
