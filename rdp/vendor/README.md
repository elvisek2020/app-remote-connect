# Upravené knihovny

`ironrdp-tls` 0.3.2 z [IronRDP](https://github.com/Devolutions/IronRDP) (MIT nebo Apache-2.0). Změny jsou v kódu označené slovem `RemoteApps`:

- Na Apple zařízeních ověřuje certifikát systém. Původní verze čte kořenové certifikáty ze souborů, které na iOS aplikace nevidí, takže by se tam spojení nikdy nenavázalo.
- Ve Windows také. Většinu kořenových certifikátů si Windows stahují, až když je jejich vlastní ověření potřebuje, takže v načteném seznamu by chyběly. Ověření systémem navíc zná zneplatněné certifikáty a pravidla nastavená firmou.
- Klíče relace se nezapisují do souboru podle proměnné `SSLKEYLOGFILE`.
- Počítá přijaté bajty pro měření obrazu (`received.rs`). IronRDP vlastní spojení předat neumožňuje.
- Nepustí spojení na jiný server, než který zadal uživatel (`endpoint.rs`). Klient IronRDP přesměrování serveru (Server Redirection) sleduje sám, vypnout to nejde: k cíli by se přihlásil stejným heslem, nabídl mu sdílenou složku a jeho certifikát by přijal jen podle toho, co o něm řekl přesměrující server. Tady se spojení zastaví ještě před TLS, takže i před heslem, a certifikát vždycky posuzuje aplikace. Přesměrování bez nové adresy funguje dál. Hlídají to testy v `rdp/core/src/session.rs` a `testing/rdp/core-test.sh`.

`ironrdp-egfx-native` 0.3.0 (MIT nebo Apache-2.0) je dekodér H.264 pro Windows nad Media Foundation. Změny:

- Funkce z `mfplat.dll` si načte až za běhu, a jen ze systémové složky (`mfplat.rs`). Windows v edici N ji nemají a knihovna RDP by se tam jinak vůbec nenačetla. Takhle tam chybí jen H.264. Hlídá to `rdp/build-windows.sh`, které jinou závislost na DLL odmítne.

Na Applu se nepoužívá, dekodér nad VideoToolbox je v `rdp/core/src/h264`.

`ironrdp-rdpdr-native` 0.10.0 (MIT nebo Apache-2.0) obsluhuje sdílenou složku. Je to zkrácená kopie:

- Zůstala jen práce se složkou. Tiskárny, čipové karty, porty, celé disky a režim pro stahování jsou pryč, aby je knihovna nemohla nabídnout a nepotřebovala další DLL. Chybí i většina původních testů; chování hlídají testy v `rdp/core/src/disk.rs` a `testing/rdp/core-test.sh`.
- Funguje i na iPhonu a iPadu, původní jen na Macu a v Linuxu.
- Na Applu posílá jména složená (NFC). Mac je může mít uložená rozložená a Windows by pak soubor podle jména nenašly.
- Zachová čas změny souboru a potvrdí uložení na disk (původní verze čas zahodí a uložení odmítne).
- Na Applu umí zápis na konec souboru, když ho server označí zvláštním místem zápisu. Původní verze ho odmítne, ve Windows to umí.
- Disk se hlásí jako `RemoteApps` a `exFAT`. U původního `FAT32` by Windows odmítly soubory nad 4 GB.

Práci se soubory volá `rdp/core/src/disk.rs` z vlastního vlákna, aby pomalý disk nezastavil obraz.

Při přechodu na novější IronRDP změny přenes, nebo je nabídni autorům.
