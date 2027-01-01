# Původ

Balíčky z projektu [Marionette](https://github.com/TuringSoftware/Marionette), verze v1.0.2, commit `97a08a780c8e7084ecccc5fc08935f0a2e3eb863`, převzaté 30. 12. 2026. Licence Apache-2.0, viz `LICENSE-APACHE` a `NOTICE`.

Vynecháno je všechno pod GPL: `App/`, `Packages/SwiftVNCClient` a také `Packages/MarionetteKit`, který na něj odkazuje. Tenhle kód se nesmí kopírovat ani jako předloha. Dokumentace zůstala jen u originálu, například [popis protokolu](https://github.com/TuringSoftware/Marionette/blob/main/Docs/protocol/apple-screen-sharing.md).

## Vlastní úpravy

V kódu jsou označené slovem `RemoteApps`. Při přechodu na novější verzi je přenes, nebo nabídni autorům.

- `PasteboardArchive.decode` nechává prázdné značky `org.nspasteboard.*`. Bez nich by se heslo ze správce hesel přeneslo jako běžný text. Test `emptyConfidentialMarkerIsKept`.
- `SSHShell.swift` a `ShellTests.swift` v balíčku SwiftSSH2 jsou naše: interaktivní terminál. `SSHConnection.openShell` ho zpřístupňuje aplikaci.
- `SSHChannel.read` po konci spojení nejdřív vydá, co už dorazilo, a pozná řádně ukončený kanál (`SSHSession.hidingTransportEnd`). `libssh2` by jinak poslední výstup zahodila. Test `outputBeforeAClosedConnectionIsNotLost`.
- `SSHPrivateKeyFile.swift` a funkce `remoteapps_ssh2_public_key` a `remoteapps_ssh2_open_private_key` v `shim.c` jsou naše: ověří importovaný klíč stejným kódem, jakým se pak přihlašuje. `shim.c` si bere vnitřní hlavičku `libssh2_priv.h`, takže změnu vnitřních funkcí v nové verzi ohlásí překladač.
- `SSHSession.hostKeyAlgorithms` drží pořadí, ve kterém si aplikace říká o klíč serveru. `libssh2` si ho mezi verzemi mění a server by pak ukázal jiný klíč, než jaký má uživatel schválený, takže by se připojení zablokovalo. Seznam se nesmí měnit. Certifikáty v něm nejsou, po každém obnovení by vypadaly jako změněný klíč. Test `asksForTheSameHostKeyAsEarlierVersions`.
- `LibraryProbe` v testech balíčku SwiftSSH2 je naše a sahá přímo do `libssh2`. `LocalSSHServer` kvůli testům zná víc klíčů serveru, jejich certifikáty a další nastavení.
- `SSHSession.authenticate` rozlišuje ztracené spojení a nepodporovaný podpis od odmítnutého nebo nečitelného klíče.
- `SSHConnection` se po odmítnutém klíči neptá serveru znovu na způsoby přihlášení, pokud nemusí (server to počítá jako další neúspěch), dává odvození klíče z hesla 60 s a vrací heslo, které klíč otevřelo (`unlockedPassphrase`).
- `SSHSession.authenticate` předává místo chybějícího hesla ke klíči prázdný text. Bez hesla by se na něj OpenSSL ptalo v terminálu.
- `SSHChannel.isFreed` je čitelné v celém balíčku a kontroluje se před čtením a zápisem, aby se nesáhlo na uvolněný kanál.
- `TCPByteStream.map` hlásí přerušené spojení (reset) jako ztrátu sítě, ne jako řádné ukončení, aby se obnovilo samo.

- `SSHConnection.openShell` a `SSHSession.openShell` umí místo shellu spustit příkaz (`command`), kvůli pokračování v `tmux`.
- `SSHConnection.canRepeatLogin` řekne, jestli se další spojení přihlásí bez uživatele. Okno Soubory podle toho pozná, že musí použít spojení terminálu.
- `SFTPFileTransfer` je z větší části naše: procházení a přenosy mají každé svůj kanál SFTP a volání v něm jdou po jednom, protože si `libssh2` stav rozdělaného požadavku drží v kanálu. Přibyly úpravy souborů a `send` a `fetch`, které se vrátí, až když už nic nezapisují. Test `browsingGoesOnDuringATransfer`.
- `SFTPClient.download` po konci porovná velikost se souborem na serveru. `libssh2` totiž zkrácenou odpověď bere jako konec souboru ([#2735](https://github.com/libssh2/libssh2/issues/2735)). `SFTPClient.replace` přejmenuje přes existující soubor, `attributes(of:followsLink:)` popíše i samotný odkaz a `list` má strop počtu položek. Test `replacingAFileAndLookingAtALink`. Před koncem `download` čeká, až je soubor na disku, a chybu při zavření nezahodí: síťový disk ji někdy ohlásí až tam.
- `TransferProgress.savedName` nese jméno, pod kterým Mac nahraný soubor uložil. Originál ho jen zapisuje do diagnostiky.
- `SSHError.isConnectionLoss` pozná konec spojení i mezi chybami `libssh2`.
- `PictureScaling` a `AppleScreenSharingBackend.pictureScale` v balíčku AppleScreenSharing řeknou Macu o menší obraz zprávou `SetServerScaling`, kterou originál zná, ale neposílá. Jak se zachová skutečný Mac, není ověřené. `ScriptedMac` ji kvůli testu `aSmallerPictureKeepsThePointerInPlace` umí taky.

- V testech balíčku AppleScreenSharing je naše `StandInServer.swift`: zpřístupní `ScriptedMac` přes TCP pro klienta ve Windows (`testing/mac/serve.sh`). `ScriptedMac.swift` kvůli tomu zná schránku od klienta a volbu `takesOver`; bez ní se chová jako dřív.
- `Scripts/build-deps.sh` dává OpenSSL jako místo pro nastavení prázdnou systémovou složku. Původně to byla složka sestavení, takže cesta do domovské složky zůstala v aplikaci a knihovna by z ní nastavení četla.

## Knihovny třetích stran

OpenSSL, libsrtp a libssh2 stahuje `vendor/bootstrap.sh` v pevně daných commitech. Běžné nástroje je nehlídají, jednou měsíčně je porovnej s novými vydáními a hlášenými chybami.

- **OpenSSL 3.5.10** (`938b2b47`, značka `openssl-3.5.10`). Řada 3.5 má podporu do 8. 4. 2030.
- **libssh2** nemá od října 2024 vydání (1.11.1), opravy jsou jen v hlavní větvi. Připnutý je `b3c04ffb` z 18. 12. 2026: poslední oprava kódu, který aplikace používá, a automatické testy autorů u ní prošly. Obsahuje opravy CVE-2025-15661, CVE-2026-7598, CVE-2026-55199, CVE-2026-55200, CVE-2026-58050, CVE-2026-58051, CVE-2026-66032 až CVE-2026-66035 a GHSA-949f-w9qj-9q6h. Až vyjde další vydání, přejdi na něj.
- **`Patches/libssh2.patch`** opravuje dva pády, které může vyvolat server nebo kdokoli po cestě a které zatím nemá ani hlavní větev. Jakmile autoři přijmou vlastní opravy, soubor smaž.
  - Server pošle uprostřed spojení žádost o nové klíče a hned za ní kus dalšího paketu. Chyba přibyla v létě 2026, oprava je rozpracovaná v [#2754](https://github.com/libssh2/libssh2/pull/2754). Test `aPacketCutShortDuringKeyExchangeIsKept`.
  - Paket má délku, která není násobkem bloku šifry. Knihovna na to má `assert`, který by ukončil celou aplikaci. Oprava je rozpracovaná v [#2741](https://github.com/libssh2/libssh2/pull/2741). Test `aPacketOfImpossibleLengthIsRefused`.
- **Vypnuté staré šifry.** Nová `libssh2` bez zvláštního zapnutí neumí podpisy, výměnu klíčů ani kontrolní součty se SHA-1 a MD5, klíče DSA, RC4, Blowfish a CAST. Zůstává to tak, `ssh` v macOS většinu z nich taky nenabízí. Zapnutá je jen 3DES, protože s ní můžou být zašifrované už importované klíče.
