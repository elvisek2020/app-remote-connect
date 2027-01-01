#!/usr/bin/env python3
"""Vypíše, do kdy platí podpis aplikace: konec profilu a konec certifikátu, kterým je podepsaná. Platí ten dřívější.

    python3 signature.py <cesta k RemoteApps.app>   pro Mac, iPhone i iPad

Volá to install.sh a publish.sh. V aplikaci totéž počítá AppSignature.swift.
"""
import datetime, pathlib, plistlib, subprocess, sys, tempfile

WARNING = 30


def output(*command):
    return subprocess.run(command, check=True, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL).stdout


def profile_end(app):
    for name in ("Contents/embedded.provisionprofile", "embedded.mobileprovision"):
        if (app / name).is_file():
            return plistlib.loads(output("security", "cms", "-D", "-i", str(app / name)))["ExpirationDate"]
    sys.exit("V aplikaci není profil, takže nejde zjistit, do kdy platí.")


def certificate_end(app):
    with tempfile.TemporaryDirectory() as folder:
        # Řetěz certifikátů, první je ten, kterým je aplikace podepsaná.
        output("codesign", "-d", f"--extract-certificates={folder}/certifikat", str(app))
        line = output("/usr/bin/openssl", "x509", "-inform", "DER", "-in", f"{folder}/certifikat0", "-noout", "-enddate").decode()
    return datetime.datetime.strptime(line.strip().removeprefix("notAfter="), "%b %d %H:%M:%S %Y GMT")


def day(date):
    return f"{date.day}. {date.month}. {date.year}"


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    app = pathlib.Path(sys.argv[1])
    try:
        profile, certificate = profile_end(app), certificate_end(app)
    except (subprocess.CalledProcessError, FileNotFoundError, KeyError, ValueError) as problem:
        sys.exit(f"Platnost podpisu nejde přečíst: {problem}")
    end, now = min(profile, certificate), datetime.datetime.now(datetime.timezone.utc).replace(tzinfo=None)
    days = (end - now).days
    print(f"Profil platí do {day(profile)}, certifikát do {day(certificate)}.")
    if days < WARNING:
        print(f"POZOR: aplikace se přestane spouštět {day(end)}, zbývá dní: {max(days, 0)}. Do té doby musí vyjít další verze s novým podpisem.")


main()
