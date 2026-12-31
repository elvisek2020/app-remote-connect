# Upravené knihovny

`ironrdp-tls` 0.3.2 z [IronRDP](https://github.com/Devolutions/IronRDP) (MIT nebo Apache-2.0). Změny jsou v kódu označené slovem `RemoteApps`:

- Na Apple zařízeních ověřuje certifikát systém. Původní verze čte kořenové certifikáty ze souborů, které na iOS aplikace nevidí, takže by se tam spojení nikdy nenavázalo.
- Ve Windows také. Většinu kořenových certifikátů si Windows stahují, až když je jejich vlastní ověření potřebuje, takže v načteném seznamu by chyběly. Ověření systémem navíc zná zneplatněné certifikáty a pravidla nastavená firmou.
- Klíče relace se nezapisují do souboru podle proměnné `SSLKEYLOGFILE`.

`ironrdp-egfx-native` 0.3.0 je náhrada se stejným rozhraním, ale bez obsahu, protože ji `ironrdp-client` ve Windows chce vždy. Původní dekodér H.264 potřebuje `mfplat.dll`, kterou Windows v edici N nemají, takže by se tam knihovna RDP vůbec nenačetla. Obraz se tak ve Windows přenáší stejně jako na Applu, tedy bez H.264.

Při přechodu na novější IronRDP změny přenes, nebo je nabídni autorům.
