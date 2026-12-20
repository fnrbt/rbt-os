#ifndef BROWSER_TLS_H
#define BROWSER_TLS_H

/* One session per connected socket. The reader can suspend the calling
 * transfer but must return actual data, EOF or failure, never EAGAIN.
 * Caller owns the socket even on failure. No plaintext fallback. */
typedef long (*tls_reader)(long fd, void *buf, unsigned n);
int tls_open(int fd, const char *dns_name, tls_reader reader); /* 0 after verification, <0 on error */
long tls_write(int fd, const void *buf, long n); /* n, or <0 */
long tls_read(int fd, void *buf, long n); /* bytes, 0 on close_notify, <0 on error */
void tls_close(int fd); /* release after successful open, before closing fd */

#endif
