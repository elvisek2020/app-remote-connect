"""SSH server, který se chová hůř než OpenSSH. Přijme každé heslo, chování určuje jméno uživatele:
stderr   napíše chybu do chybového výstupu a zavře jen kanál
abrupt   vypíše řádek a hned zavře celé spojení
refuse   odmítne terminál
drop     zavře spojení místo odpovědi na žádost o terminál
keydrop  zavře spojení místo odpovědi na klíč
flaky    po otevření terminálu spojení vždycky přeruší bez rozloučení
noexec   odmítne spustit příkaz, třeba tmux, ale obyčejný terminál funguje: vypíše „obycejny terminal“ a vrací, co dostane, dokud nepřijde „exit“ a Enter
Spustit příkaz odmítnou i ostatní, po něm ale u nich terminál nevydrží.
Klíče RSA nepřijímá od nikoho.
"""
import socket
import threading

import paramiko

KEY = paramiko.RSAKey.generate(2048)


class Server(paramiko.ServerInterface):
    def __init__(self, transport):
        self.transport = transport

    def get_allowed_auths(self, username):
        return "publickey,password"

    def check_auth_publickey(self, username, key):
        if username == "keydrop":
            self.transport.sock.shutdown(socket.SHUT_RDWR)
        return paramiko.AUTH_FAILED

    def check_auth_password(self, username, password):
        self.user = username
        return paramiko.AUTH_SUCCESSFUL

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED

    def check_channel_pty_request(self, *args):
        if self.user == "drop":
            self.transport.sock.shutdown(socket.SHUT_RDWR)
        return self.user != "refuse"

    def check_channel_exec_request(self, channel, command):
        return False

    def check_channel_shell_request(self, channel):
        threading.Timer(0.1, self.serve, [channel]).start()
        return True

    def serve(self, channel):
        if self.user == "stderr":
            channel.send_stderr(b"ucet je zablokovany\r\n")
            channel.close()
        elif self.user == "abrupt":
            channel.send(b"posledni radek\r\n")
            channel.close()
            self.transport.close()
        elif self.user == "flaky":
            self.transport.sock.shutdown(socket.SHUT_RDWR)
        elif self.user == "noexec":
            channel.send(b"obycejny terminal\r\n")
            typed = b""
            while b"exit\r" not in typed and (data := channel.recv(1024)):
                channel.sendall(data)
                typed += data.replace(b"\n", b"\r")
            channel.close()


def handle(client):
    transport = paramiko.Transport(client, disabled_algorithms={"pubkeys": ["rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"]})
    transport.add_server_key(KEY)
    transport.start_server(server=Server(transport))


listener = socket.create_server(("0.0.0.0", 2222))
while True:
    client, _ = listener.accept()
    threading.Thread(target=handle, args=[client], daemon=True).start()
