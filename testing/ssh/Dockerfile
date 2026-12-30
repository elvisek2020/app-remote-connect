FROM debian:trixie-slim
RUN apt-get update && apt-get install -y --no-install-recommends openssh-server vim htop tmux locales procps ncurses-term && rm -rf /var/lib/apt/lists/* \
    && sed -i 's/# cs_CZ.UTF-8/cs_CZ.UTF-8/' /etc/locale.gen && locale-gen && echo 'LANG=cs_CZ.UTF-8' > /etc/default/locale \
    && useradd -m -s /bin/bash tester && mkdir -p /run/sshd && rm -f /etc/ssh/ssh_host_*
CMD ssh-keygen -A >/dev/null && echo "tester:$PW" | chpasswd && exec /usr/sbin/sshd -D -e
