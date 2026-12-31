"""Další nezvyklé servery SSH, které OpenSSH ani testing/ssh/rude.py nenapodobí. Správné heslo je „heslo“,
chování určuje jméno uživatele:
otazky     neumí heslo přímo, ptá se na něj jednou otázkou se skrytou odpovědí
dveotazky  ptá se na heslo i na kód najednou
viditelna  ptá se otázkou, u které je odpověď vidět
kod        po správném hesle chce ještě kód z telefonu
nic        přihlášení nechce žádné
sbohem     na špatné heslo odpoví rozloučením, ne odmítnutím
mlcipri    na přihlášení nikdy neodpoví
mlciterm   na žádost o terminál nikdy neodpoví
nechce     odmítne otevřít kanál
zaplava    pošle víc, než klient dovolil
klice      uprostřed výstupu vymění klíče
cizi       uprostřed výstupu vymění klíče a prokáže se jiným
pocitadlo  vypíše, kolikrát dostal které heslo
"""
import collections
import socket
import threading
import time

import paramiko
from paramiko.common import cMSG_CHANNEL_DATA, cMSG_DISCONNECT

KEY = paramiko.ECDSAKey.generate()
OTHER = paramiko.ECDSAKey.generate()
SEEN = collections.Counter()


class Server(paramiko.ServerInterface):
    def __init__(self, transport):
        self.transport = transport
        self.user = None
        self.passed = False

    def get_allowed_auths(self, username):
        self.user = username
        if username in ("otazky", "dveotazky", "viditelna") or self.passed:
            return "keyboard-interactive"
        return "password"

    def check_auth_none(self, username):
        self.user = username
        return paramiko.AUTH_SUCCESSFUL if username == "nic" else paramiko.AUTH_FAILED

    def check_auth_password(self, username, password):
        SEEN[password] += 1
        if username == "mlcipri":
            time.sleep(60)
        if password != "heslo":
            if username == "sbohem":
                message = paramiko.Message()
                message.add_byte(cMSG_DISCONNECT)
                message.add_int(2)
                message.add_string("Too many authentication failures\x1b[2J")
                message.add_string("en")
                self.transport._send_message(message)
                time.sleep(0.3)
                self.transport.close()
            return paramiko.AUTH_FAILED
        if username == "kod":
            self.passed = True
            return paramiko.AUTH_PARTIALLY_SUCCESSFUL
        return paramiko.AUTH_SUCCESSFUL

    def check_auth_interactive(self, username, submethods):
        if username == "dveotazky":
            return paramiko.InteractiveQuery("", "", ("Password: ", False), ("Code: ", False))
        return paramiko.InteractiveQuery("", "", ("Password: ", username == "viditelna"))

    def check_auth_interactive_response(self, responses):
        SEEN.update(responses)
        return paramiko.AUTH_SUCCESSFUL if list(responses) == ["heslo"] else paramiko.AUTH_FAILED

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED if self.user == "nechce" else paramiko.OPEN_SUCCEEDED

    def check_channel_pty_request(self, *args):
        if self.user == "mlciterm":
            time.sleep(60)
        return True

    def check_channel_shell_request(self, channel):
        threading.Timer(0.1, self.serve, [channel]).start()
        return True

    def serve(self, channel):
        if self.user == "zaplava":
            for _ in range(200):
                message = paramiko.Message()
                message.add_byte(cMSG_CHANNEL_DATA)
                message.add_int(channel.remote_chanid)
                message.add_string(b"x" * 30000)
                self.transport._send_user_message(message)
        elif self.user in ("klice", "cizi"):
            channel.sendall(b"pred\r\n")
            if self.user == "cizi":
                self.transport.server_key_dict.clear()
                self.transport.add_server_key(OTHER)
            self.transport.renegotiate_keys()
            channel.sendall(b"po\r\n")
        elif self.user == "pocitadlo":
            channel.sendall(repr(sorted(SEEN.items())).encode() + b"\r\n")
            channel.close()
        else:
            channel.sendall(b"ahoj\r\n")


def handle(client):
    transport = paramiko.Transport(client)
    transport.add_server_key(KEY)
    transport.start_server(server=Server(transport))


listener = socket.create_server(("0.0.0.0", 2225))
while True:
    client, _ = listener.accept()
    threading.Thread(target=handle, args=[client], daemon=True).start()
