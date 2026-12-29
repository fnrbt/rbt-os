// Formats one SetTransform call as exact bytes, for comparing captures:
//   TRANSFORM <state, 8 hex digits> <matrix bytes in memory order, 128 hex digits>\n
// Include after d3d9.h. Uses no libc and never loads the matrix as floats.
#ifndef TRANSFORM_AUDIT_H
#define TRANSFORM_AUDIT_H

enum { TRANSFORM_AUDIT_LENGTH = 10 + 8 + 1 + 128 + 1 };

_Static_assert(sizeof(D3DMATRIX) == 64, "D3DMATRIX must be 64 bytes");

// Fills line completely; it is not null-terminated.
static void TransformAuditFormat(char line[TRANSFORM_AUDIT_LENGTH], DWORD state,
                                 const D3DMATRIX *matrix)
{
    const char *digits = "0123456789ABCDEF";
    const unsigned char *bytes = (const unsigned char *)matrix;
    int n = 0;

    for (const char *s = "TRANSFORM "; *s; s++)
        line[n++] = *s;
    for (int shift = 28; shift >= 0; shift -= 4)
        line[n++] = digits[(state >> shift) & 15];
    line[n++] = ' ';
    for (int i = 0; i < 64; i++) {
        line[n++] = digits[bytes[i] >> 4];
        line[n++] = digits[bytes[i] & 15];
    }
    line[n] = '\n';
}

#endif
