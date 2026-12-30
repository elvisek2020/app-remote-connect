# Původ

Balíčky z projektu [Marionette](https://github.com/TuringSoftware/Marionette), verze v1.0.2, commit `97a08a780c8e7084ecccc5fc08935f0a2e3eb863`, převzaté 30. 12. 2026 beze změn. Licence Apache-2.0, viz `LICENSE-APACHE` a `NOTICE`.

Vynecháno je všechno pod GPL: `App/`, `Packages/SwiftVNCClient` a také `Packages/MarionetteKit`, který na něj odkazuje. Tenhle kód se nesmí kopírovat ani jako předloha. Dokumentace zůstala jen u originálu, například [popis protokolu](https://github.com/TuringSoftware/Marionette/blob/main/Docs/protocol/apple-screen-sharing.md).

OpenSSL, libsrtp a libssh2 stahuje `vendor/bootstrap.sh` v pevně daných commitech.
