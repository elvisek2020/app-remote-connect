FROM debian:trixie-slim
RUN apt-get update && apt-get install -y --no-install-recommends openssh-server vim htop tmux locales procps ncurses-term python3-paramiko && rm -rf /var/lib/apt/lists/* \
    && sed -i 's/# cs_CZ.UTF-8/cs_CZ.UTF-8/' /etc/locale.gen && locale-gen && echo 'LANG=cs_CZ.UTF-8' > /etc/default/locale \
    && for u in tester prisny oboje; do useradd -m -s /bin/bash $u; done \
    && printf '%s\n' 'Match User prisny' ' MaxAuthTries 2' 'Match User oboje' ' AuthenticationMethods publickey,password' \
       ' AuthorizedKeysCommand /bin/cat /home/tester/.ssh/authorized_keys' ' AuthorizedKeysCommandUser root' >> /etc/ssh/sshd_config \
    && mkdir -p /run/sshd && rm -f /etc/ssh/ssh_host_*
COPY rude.py /rude.py
CMD (while :; do python3 /rude.py; sleep 1; done) & ssh-keygen -A >/dev/null && for u in tester prisny oboje; do echo "$u:$PW"; done | chpasswd && exec /usr/sbin/sshd -D -e
