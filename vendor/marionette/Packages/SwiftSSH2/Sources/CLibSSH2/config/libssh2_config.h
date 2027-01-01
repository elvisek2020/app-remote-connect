/*
 * Copyright © 2026 Turing Software, LLC
 * SPDX-License-Identifier: Apache-2.0
 *
 * Build configuration for libssh2 on Apple platforms, written by hand in place of the one its
 * CMake build would generate. Crypto comes from OpenSSL.
 */
#ifndef MARIONETTE_LIBSSH2_CONFIG_H
#define MARIONETTE_LIBSSH2_CONFIG_H

#define LIBSSH2_OPENSSL 1

/* RemoteApps: off by default, but ssh-keygen can encrypt a key file with it, and such keys may already be
 * imported. Everything else libssh2 turns off (SHA-1 and MD5 signatures, key exchanges and MACs, DSA, RC4,
 * Blowfish, CAST) stays off. */
#define LIBSSH2_3DES_ENABLE 1

#define HAVE_UNISTD_H 1
#define HAVE_INTTYPES_H 1
#define HAVE_SYS_SELECT_H 1
#define HAVE_SYS_UIO_H 1
#define HAVE_SYS_IOCTL_H 1
#define HAVE_SYS_UN_H 1
#define HAVE_MEMSET_S 1
#define HAVE_POLL 1
#define HAVE_O_NONBLOCK 1

#endif
