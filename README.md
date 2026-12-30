# RemoteApps

Vlastní klient pro vzdálený přístup na Mac, iPad a iPhone, později i Windows. Pilotní verze umí Sdílení obrazovky macOS (VNC s přihlášením účtem Macu), volitelně přes SSH tunel. Co přijde dál, je v [docs/PLAN.md](docs/PLAN.md).

## Sestavení

Potřebuješ Xcode 27 a `xcodegen`. Poprvé stáhni a sestav knihovny třetích stran:

```bash
vendor/bootstrap.sh
```

Do souboru `apple/Local.xcconfig` (není v gitu) napiš svůj tým pro podepisování:

```
DEVELOPMENT_TEAM = XXXXXXXXXX
```

Pak vytvoř projekt a otevři ho:

```bash
cd apple && xcodegen generate && open RemoteApps.xcodeproj
```

Schéma `RemoteApps` spustíš na Macu, v simulátoru i na zařízení. Bez vzdáleného Macu jde aplikace vyzkoušet přes „Vyzkoušet ukázku“.

## Testy

```bash
cd apple/Packages/RemoteKit && swift test
```

Testy ovládání běží v simulátoru přes schéma `iOSUITests`. Testy převzatých balíčků spustí `vendor/test.sh`.

## Struktura

| Složka | Obsah |
|---|---|
| `apple/App` | Obrazovky aplikace |
| `apple/Packages/RemoteKit` | Profily, hesla, relace, vstup (`RemoteKit`) a plocha s obrazem (`RemoteSurface`) |
| `vendor/marionette` | Převzaté balíčky, viz [UPSTREAM.md](vendor/marionette/UPSTREAM.md) |
| `docs` | Zadání a plán |

## Bezpečnost

- K Macu se aplikace připojí jen přihlášením, při kterém Mac prokáže znalost hesla (SRP), a jen šifrovaně. Slabší přihlášení odmítne.
- Hesla jsou jen v Klíčence. Profily v `Application Support/RemoteApps` žádné heslo neobsahují.
- Změněný klíč SSH serveru spojení zablokuje.
- Port 5900 nevystavuj do internetu. Používej místní síť, VPN nebo SSH tunel.
