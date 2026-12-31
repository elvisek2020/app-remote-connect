#include <string.h>
#include <openssl/err.h>
#include <openssl/evp.h>
#include "KeyPairCheck.h"

/* libssh2 soukromé klíče čte, ale tyhle funkce nemá v hlavičkách. Klíč je v nich EVP_PKEY, protože knihovna je sestavená
 * s OpenSSL 3. */
typedef struct _LIBSSH2_SESSION LIBSSH2_SESSION;
int libssh2_init(int flags);
LIBSSH2_SESSION *libssh2_session_init_ex(void *alloc, void *free, void *realloc, void *abstract);
int libssh2_session_free(LIBSSH2_SESSION *session);
typedef int open_key(EVP_PKEY **key, LIBSSH2_SESSION *session, const char *file, size_t length, const unsigned char *passphrase);
open_key _libssh2_ed25519_new_private_frommemory, _libssh2_rsa_new_private_frommemory, _libssh2_ecdsa_new_private_frommemory;

_Static_assert(OPENSSL_VERSION_MAJOR == 3, "EVP_PKEY plati jen pro OpenSSL 3");

enum { ED25519_LENGTH = 32, LARGEST_RSA_BITS = 16384 };

/* Zkušební podpis soukromou částí a ověření veřejnou. */
static int signs(EVP_PKEY *key) {
    static const unsigned char message[] = "RemoteApps";
    unsigned char signature[LARGEST_RSA_BITS / 8];
    size_t length = sizeof(signature);
    int size = EVP_PKEY_get_size(key), matches = 0;
    /* Podpis obřím klíčem z cizího souboru by trval minuty. */
    if (size <= 0 || (size_t)size > sizeof(signature)) return 0;
    EVP_MD_CTX *signer = EVP_MD_CTX_new(), *verifier = EVP_MD_CTX_new();
    if (signer && verifier &&
        EVP_DigestSignInit(signer, NULL, EVP_sha256(), NULL, key) == 1 &&
        EVP_DigestSign(signer, signature, &length, message, sizeof(message)) == 1 &&
        EVP_DigestVerifyInit(verifier, NULL, EVP_sha256(), NULL, key) == 1)
        matches = EVP_DigestVerify(verifier, signature, length, message, sizeof(message)) == 1;
    EVP_MD_CTX_free(signer);
    EVP_MD_CTX_free(verifier);
    return matches;
}

/* U Ed25519 se veřejná část počítá ze soukromé, takže stačí porovnat, co vyšlo. */
static int derives(EVP_PKEY *key, const unsigned char *public_key, size_t length) {
    unsigned char derived[ED25519_LENGTH];
    size_t derived_length = sizeof(derived);
    return length > ED25519_LENGTH && EVP_PKEY_get_raw_public_key(key, derived, &derived_length) == 1 && derived_length == ED25519_LENGTH &&
           memcmp(derived, public_key + length - ED25519_LENGTH, ED25519_LENGTH) == 0;
}

int remoteapps_key_pair_matches(remoteapps_key_kind kind, const char *file, size_t file_length, const char *passphrase,
                                const unsigned char *public_key, size_t public_key_length) {
    open_key *open = kind == REMOTEAPPS_KEY_ED25519 ? _libssh2_ed25519_new_private_frommemory
                     : kind == REMOTEAPPS_KEY_RSA   ? _libssh2_rsa_new_private_frommemory
                                                    : _libssh2_ecdsa_new_private_frommemory;
    LIBSSH2_SESSION *session = libssh2_init(0) == 0 ? libssh2_session_init_ex(NULL, NULL, NULL, NULL) : NULL;
    if (!session) return 0;
    EVP_PKEY *key = NULL;
    int matches = 0;
    if (open(&key, session, file, file_length, (const unsigned char *)passphrase) == 0 && key)
        matches = kind == REMOTEAPPS_KEY_ED25519 ? derives(key, public_key, public_key_length) : signs(key);
    EVP_PKEY_free(key);
    libssh2_session_free(session);
    ERR_clear_error();
    return matches;
}
