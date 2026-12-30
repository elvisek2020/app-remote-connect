# Zkouška RDP

Samostatný nástroj nad [IronRDP](https://github.com/Devolutions/IronRDP). Přihlásí se k Windows přes NLA, počká na obraz a uloží ho do `snimek.png`. Slouží k ověření počítače mimo aplikaci.

```bash
~/.cargo/bin/cargo run -- --host ADRESA --user JMÉNO
```

- Heslo se zadává skrytě do terminálu, nikam se neukládá.
- Při prvním připojení ukáže otisk certifikátu a čeká na souhlas. Schválené si pamatuje v `certifikaty.txt`, změněný spojení zablokuje.
- Server bez NLA odmítne.
- `--resize 1280x800` po připojení vyzkouší změnu rozlišení, ostatní volby vypíše `--help`.

Otisk ve Windows zjistíš v PowerShellu spuštěném jako správce:

```powershell
Get-ChildItem 'Cert:\LocalMachine\Remote Desktop' | ForEach-Object { [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($_.RawData)).Replace('-',':') }
```

Automatický test proti serveru FreeRDP v Dockeru: `testing/rdp/test.sh`.
