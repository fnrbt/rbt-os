# Wave set M4/1216-031712-3597233

- status: PENDING (queued); never gated
- submitted: 2026-12-16 03:17:12
- base baseline: ead7d38209578260
- --after: M3 U4
- files: 4 changed

## Description

M4 (track M): VFS handle-mode write, per-client VFS rings, and buf capabilities in the FS stack (requested by E, the screen recorder). (1) VFS_WRITE handle mode, mirroring VFS_READ's len bit 30: [op=3][mount][ino][off][len|1<<30][bufHandle]. The client gives the buf to the VFS (bufGiveTo h (ringReaderSerial vfsReqRing), or bufGive h vfsPid); the VFS takes it, checks PERM_WRITE (and releases it on deny), then forwards FS_WRITE handle mode [3][ino][off][len|1<<30][h] and gives the buf to the FS proc. jfs takes it, writes it chunk by chunk (scatter bufs too) and releases it. Reply [status][bytesWritten]. (2) VFS_CONNECT (op 14, before mount validation): the VFS creates a fresh request/response ring pair (up to 8 clients beyond the boot pair) and replies [1][reqRing:8 @+8][respRing:8 @+16]. The caller registers as reader of its respRing. The dispatch loop waits on all client request rings with one Choose, and each reply goes to the requesting client's response ring. Mounts and caps are unchanged and shared. (3) Capabilities: jfs gives FS_READ bufs to the VFS (reader of fsRespRing), the VFS takes them and, in handle mode, gives them on to the client (reader of its resp ring). vfsProc and jfsProc call bufCapStrict (). (4) kernel.fs VFS-T gains step 5b (vfs.fs vfsTestHandles): connect, a 1000-byte handle write at offset 14, and a handle read with a byte compare. scripts/blkfs_check.sh checks "[VFS-T] connect=1 hwrite=1000 hread=1000 match=1" and no [BUFCAP] STRICT. The remaining implicit transfers in that boot belong to V's bdev conversion (drivers retain client bufs in bdevAccept); V has that planned --after M3. selftest PASS selftest-M4-1216-025817.

## Claims (tests)

    bash scripts/blkfs_check.sh
    BFC_SMP=4 bash scripts/blkfs_check.sh
    bash scripts/storage/test_storage.sh q35-jfs

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
