/* RemoteApps: this file is not part of Marionette. Licensed like the rest of the package.
 * SPDX-License-Identifier: Apache-2.0 */
#ifndef REMOTEAPPS_LIBRARY_PROBE_H
#define REMOTEAPPS_LIBRARY_PROBE_H

/* The server asks for new keys and the same read brings the beginning of its next packet. 1 when the
 * packet is kept and finished by the next read; unpatched libssh2 loses its buffer and crashes. */
int library_probe_partial_packet_during_rekey(void);

/* A packet encrypted with `cipher` says it is `length` bytes long, which is not a whole number of blocks.
 * 1 when reading it fails; unpatched libssh2 stops the process with an assertion. */
int library_probe_refuses_packet_length(const char *cipher, unsigned int length);

#endif
