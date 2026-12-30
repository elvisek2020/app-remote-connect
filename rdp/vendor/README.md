# Upravené knihovny

`ironrdp-tls` 0.3.2 z [IronRDP](https://github.com/Devolutions/IronRDP) (MIT nebo Apache-2.0). Změny jsou v kódu označené slovem `RemoteApps`:

- Na Apple zařízeních ověřuje certifikát systém. Původní verze čte kořenové certifikáty ze souborů, které na iOS aplikace nevidí, takže by se tam spojení nikdy nenavázalo.
- Klíče relace se nezapisují do souboru podle proměnné `SSLKEYLOGFILE`.

Při přechodu na novější IronRDP změny přenes, nebo je nabídni autorům.
