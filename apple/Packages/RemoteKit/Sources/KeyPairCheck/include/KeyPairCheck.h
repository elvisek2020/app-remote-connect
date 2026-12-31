#ifndef REMOTEAPPS_KEY_PAIR_CHECK_H
#define REMOTEAPPS_KEY_PAIR_CHECK_H

#include <stddef.h>

typedef enum { REMOTEAPPS_KEY_ED25519, REMOTEAPPS_KEY_RSA, REMOTEAPPS_KEY_ECDSA } remoteapps_key_kind;

/* 1, když soukromá část souboru patří k veřejnému klíči, který je v něm zapsaný. Otevírá ho stejnými funkcemi, jakými se
 * pak přihlašuje. `public_key` je veřejný klíč ve tvaru, jaký používá SSH; `passphrase` nesmí být NULL, OpenSSL by se na
 * heslo zeptalo v terminálu. */
int remoteapps_key_pair_matches(remoteapps_key_kind kind, const char *file, size_t file_length, const char *passphrase,
                                const unsigned char *public_key, size_t public_key_length);

#endif
