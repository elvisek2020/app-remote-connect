/* RemoteApps: this file is not part of Marionette. Licensed like the rest of the package.
 * SPDX-License-Identifier: Apache-2.0 */
#include "libssh2_priv.h"
#include "mac.h"
#include "transport.h"
#include "include/LibraryProbe.h"

/* What the server has sent and the client has not read yet. */
struct feed {
    unsigned char bytes[8192];
    size_t length, offset;
};

static LIBSSH2_RECV_FUNC(receive) {
    struct feed *feed = *abstract;
    size_t count = SSH2_MIN(length, feed->length - feed->offset);
    (void)socket;
    (void)flags;
    if (!count) return -EAGAIN;
    memcpy(buffer, feed->bytes + feed->offset, count);
    feed->offset += count;
    return (ssize_t)count;
}

static LIBSSH2_SEND_FUNC(discard) {
    (void)socket;
    (void)buffer;
    (void)flags;
    (void)abstract;
    return (ssize_t)length;
}

/* An unencrypted SSH_MSG_KEXINIT that offers everything the client knows. */
static void add_kexinit(struct feed *feed, LIBSSH2_SESSION *session) {
    unsigned char *payload = feed->bytes + 5, *end = payload;
    size_t length, padding;
    *end++ = SSH_MSG_KEXINIT;
    memset(end, 0x42, 16); /* cookie */
    end += 16;
    for (int method = LIBSSH2_METHOD_KEX; method <= LIBSSH2_METHOD_LANG_SC; method++) {
        const char **names = NULL;
        unsigned char *list = end;
        int count = libssh2_session_supported_algs(session, method, &names);
        end += 4;
        for (int i = 0; i < count; i++) {
            if (i) *end++ = ',';
            memcpy(end, names[i], strlen(names[i]));
            end += strlen(names[i]);
        }
        if (names) libssh2_free(session, (void *)names);
        ssh2_htonu32(list, (uint32_t)(end - list - 4));
    }
    memset(end, 0, 5); /* no guessed packet follows, reserved */
    end += 5;
    length = (size_t)(end - payload);
    padding = 16 - (5 + length) % 8;
    memset(end, 0, padding);
    ssh2_htonu32(feed->bytes, (uint32_t)(1 + length + padding));
    feed->bytes[4] = (unsigned char)padding;
    feed->length = 5 + length + padding;
}

static LIBSSH2_SESSION *connected(struct feed *feed) {
    LIBSSH2_SESSION *session = libssh2_init(0) == 0 ? libssh2_session_init_ex(NULL, NULL, NULL, feed) : NULL;
    if (!session) return NULL;
    session->recv_cb = receive;
    session->send_cb = discard;
    session->socket_state = SSH2_SOCKET_CONNECTED;
    libssh2_session_set_blocking(session, 0);
    return session;
}

int library_probe_partial_packet_during_rekey(void) {
    /* SSH_MSG_IGNORE with no data, sent in halves. */
    static const unsigned char ignored[16] = {0, 0, 0, 12, 6, SSH_MSG_IGNORE};
    struct feed feed = {{0}, 0, 0};
    int kept = 0;
    LIBSSH2_SESSION *session = connected(&feed);
    if (!session) return 0;
    add_kexinit(&feed, session);
    memcpy(feed.bytes + feed.length, ignored, 8);
    feed.length += 8;
    if (ssh2_transport_read(session) == LIBSSH2_ERROR_EAGAIN && session->packet.total_num && session->packet.payload) {
        memcpy(feed.bytes + feed.length, ignored + 8, 8);
        feed.length += 8;
        kept = ssh2_transport_read(session) == LIBSSH2_ERROR_EAGAIN && !session->packet.total_num && feed.offset == feed.length;
    }
    libssh2_session_free(session);
    return kept;
}

int library_probe_refuses_packet_length(const char *cipher, unsigned int length) {
    unsigned char key[64] = {0}, iv[64] = {0};
    struct feed feed = {{0}, 0, 0};
    const struct crypt_method **method = ssh2_crypt_methods();
    void *encryption = NULL;
    int unused, refused = 0;
    LIBSSH2_SESSION *session = connected(&feed);
    if (!session) return 0;
    while (*method && strcmp((*method)->name, cipher)) method++;
    if (*method &&
        (*method)->init(session, *method, iv, &unused, key, &unused, 1, 0, &encryption) == 0 &&
        (*method)->init(session, *method, iv, &unused, key, &unused, 0, 0, &session->remote.crypt_abstract) == 0) {
        const struct mac_method *integrated = ssh2_mac_override(*method);
        session->remote.crypt = *method;
        session->remote.mac = integrated ? integrated : ssh2_mac_methods()[0];
        session->state |= SSH2_STATE_NEWKEYS;
        /* Long enough that the packet is complete and gets decrypted. */
        feed.length = 256;
        ssh2_htonu32(feed.bytes, length);
        if ((*method)->crypt(session, 0, feed.bytes, 16, &encryption, FIRST_BLOCK) == 0)
            refused = ssh2_transport_read(session) == LIBSSH2_ERROR_DECRYPT;
    }
    if (encryption) (*method)->dtor(session, &encryption);
    libssh2_session_free(session);
    return refused;
}
