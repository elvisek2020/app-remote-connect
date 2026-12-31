# Wine s písmy, aby v něm šlo okno WPF spustit a vyfotit (Xvfb, openbox, xdotool, import). Skutečné Windows nenahrazuje.
#   docker build --platform linux/amd64 -t remoteapps-wine-test testing/windows
# Knihovna připojení a editory běží s hotovým RemoteApps.exe. Pro připojení po síti je na Macu potřeba zkušební kopie zdrojáků:
# TcpConnector s blokujícím soketem (Rosetta na asynchronním padá) a PBKDF2 počítané v C# (Wine 10 ho neumí).
FROM debian:trixie-slim
RUN apt-get update -qq && apt-get install -y -qq --no-install-recommends \
    wine wine64 xvfb openbox xauth imagemagick x11-utils xdotool xclip procps fonts-dejavu-core python3-fonttools ca-certificates >/dev/null
ENV WINEPREFIX=/wine WINEARCH=win64 WINEDEBUG=-all DISPLAY=:9 WINEDLLOVERRIDES="mshtml=;mscoree=" LANG=C.UTF-8
COPY fonts.py /opt/
RUN wineboot -i >/dev/null 2>&1; wineserver -w; python3 /opt/fonts.py > /tmp/fonts.reg \
 && wine regedit /tmp/fonts.reg >/dev/null 2>&1 \
 && wine reg add 'HKCU\Software\Microsoft\Avalon.Graphics' /v DisableHWAcceleration /t REG_DWORD /d 1 /f >/dev/null 2>&1 \
 && wineserver -w
