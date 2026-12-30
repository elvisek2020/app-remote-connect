# Původ

Balíčky z projektu [Marionette](https://github.com/TuringSoftware/Marionette), verze v1.0.2, commit `97a08a780c8e7084ecccc5fc08935f0a2e3eb863`, převzaté 30. 12. 2026. Licence Apache-2.0, viz `LICENSE-APACHE` a `NOTICE`.

Vynecháno je všechno pod GPL: `App/`, `Packages/SwiftVNCClient` a také `Packages/MarionetteKit`, který na něj odkazuje. Tenhle kód se nesmí kopírovat ani jako předloha. Dokumentace zůstala jen u originálu, například [popis protokolu](https://github.com/TuringSoftware/Marionette/blob/main/Docs/protocol/apple-screen-sharing.md).

## Vlastní úpravy

V kódu jsou označené slovem `RemoteApps`. Při přechodu na novější verzi je přenes, nebo nabídni autorům.

- `PasteboardArchive.decode` nechává prázdné značky `org.nspasteboard.*`. Bez nich by se heslo ze správce hesel přeneslo jako běžný text. Test `emptyConfidentialMarkerIsKept`.
- `SSHShell.swift` a `ShellTests.swift` v balíčku SwiftSSH2 jsou naše: interaktivní terminál. `SSHConnection.openShell` ho zpřístupňuje aplikaci.
- `SSHChannel.read` po konci spojení nejdřív vydá, co už dorazilo, a pozná řádně ukončený kanál (`SSHSession.hidingTransportEnd`). `libssh2` by jinak poslední výstup zahodila. Test `outputBeforeAClosedConnectionIsNotLost`.
- `SSHChannel.isFreed` je čitelné v celém balíčku a kontroluje se před čtením a zápisem, aby se nesáhlo na uvolněný kanál.
- `TCPByteStream.map` hlásí přerušené spojení (reset) jako ztrátu sítě, ne jako řádné ukončení, aby se obnovilo samo.

## Knihovny třetích stran

OpenSSL, libsrtp a libssh2 stahuje `vendor/bootstrap.sh` v pevně daných commitech.
