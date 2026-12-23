/* Minimal single-process MMAP-backed PGShmem implementation for rbt-os.
 *
 * Replaces src/backend/port/sysv_shmem.c so zero SysV shmget/shmat/shmctl
 * syscalls are ever issued during Stage 1 (postgres --boot / --single).
 */
#include "postgres.h"

#include <sys/mman.h>
#include <sys/random.h>
#include <sys/stat.h>
#include <unistd.h>

#include "miscadmin.h"
#include "storage/ipc.h"
#include "storage/pg_shmem.h"
#include "utils/guc.h"
#include "utils/guc_tables.h"

#ifndef MAP_ANONYMOUS
#define MAP_ANONYMOUS MAP_ANON
#endif

unsigned long UsedShmemSegID = 0;
void *UsedShmemSegAddr = NULL;

static void *rbt_shmem_base = NULL;
static Size rbt_shmem_size = 0;

static void
rbt_shmem_detach_cb(int status, Datum arg)
{
	(void) status;
	(void) arg;
	PGSharedMemoryDetach();
}

PGShmemHeader *
PGSharedMemoryCreate(Size size, PGShmemHeader **shim)
{
	struct stat statbuf;
	void *addr;
	PGShmemHeader *hdr;

	Assert(size > MAXALIGN(sizeof(PGShmemHeader)));

	if (stat(DataDir, &statbuf) < 0)
		ereport(FATAL,
				(errcode_for_file_access(),
				 errmsg("could not stat data directory \"%s\": %m", DataDir)));

	SetConfigOption("huge_pages_status", "off",
					PGC_INTERNAL, PGC_S_DYNAMIC_DEFAULT);

	/* Round up to 4 KiB page boundary */
	size = (size + (Size) 4095) & ~(Size) 4095;

	addr = mmap(NULL, size, PROT_READ | PROT_WRITE,
				MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
	if (addr == MAP_FAILED)
		ereport(FATAL,
				(errcode(ERRCODE_OUT_OF_MEMORY),
				 errmsg("could not allocate %zu bytes of shared memory: %m",
						size)));

	memset(addr, 0, sizeof(PGShmemHeader));

	hdr = (PGShmemHeader *) addr;
	hdr->magic = PGShmemMagic;
	hdr->creatorPID = getpid();
	hdr->totalsize = size;
	hdr->freeoffset = MAXALIGN(sizeof(PGShmemHeader));
	hdr->dsm_control = 0;
	hdr->index = NULL;
	hdr->device = statbuf.st_dev;
	hdr->inode = statbuf.st_ino;

	rbt_shmem_base = addr;
	rbt_shmem_size = size;
	UsedShmemSegAddr = addr;
	UsedShmemSegID = 1;

	*shim = hdr;

	on_shmem_exit(rbt_shmem_detach_cb, (Datum) 0);
	return hdr;
}

bool
PGSharedMemoryIsInUse(unsigned long id1, unsigned long id2)
{
	(void) id1;
	(void) id2;
	return false;
}

#ifdef EXEC_BACKEND
void
PGSharedMemoryReAttach(void)
{
	/* Not used in single-user Stage 1 */
}

void
PGSharedMemoryNoReAttach(void)
{
	/* Not used in single-user Stage 1 */
}
#endif

void
PGSharedMemoryDetach(void)
{
	if (rbt_shmem_base != NULL)
	{
		(void) munmap(rbt_shmem_base, rbt_shmem_size);
		rbt_shmem_base = NULL;
		rbt_shmem_size = 0;
	}
	UsedShmemSegAddr = NULL;
	UsedShmemSegID = 0;
}

void
GetHugePageSize(Size *hugepagesize, int *mmap_flags)
{
	if (hugepagesize)
		*hugepagesize = 2 * 1024 * 1024;
	if (mmap_flags)
		*mmap_flags = 0;
}

bool
check_huge_page_size(int *newval, void **extra, GucSource source)
{
	(void) extra;
	(void) source;
	if (*newval != 0)
	{
		GUC_check_errdetail("\"huge_page_size\" must be 0 on this platform.");
		return false;
	}
	return true;
}

bool
pg_strong_random(void *buf, size_t len)
{
	uint8 *p = (uint8 *) buf;
	while (len > 0)
	{
		ssize_t n = getrandom(p, len, 0);
		if (n <= 0)
		{
			if (n < 0 && errno == EINTR)
				continue;
			return false;
		}
		p += (size_t) n;
		len -= (size_t) n;
	}
	return true;
}

void
pg_strong_random_init(void)
{
}

/* Single-process anonymous-mmap DSM implementation (replaces dsm_impl.c).
 * Avoids requiring MAP_SHARED on regular files under /pgdata/pg_dynshmem.
 */
const struct config_enum_entry dynamic_shared_memory_options[] = {
	{"mmap", DSM_IMPL_MMAP, false},
	{NULL, 0, false}
};

int dynamic_shared_memory_type = DSM_IMPL_MMAP;
int min_dynamic_shared_memory = 0;

#define RBT_DSM_MAX_SEGS 32

typedef struct rbt_dsm_seg {
	bool		in_use;
	dsm_handle	handle;
	void	   *addr;
	Size		size;
} rbt_dsm_seg_t;

static rbt_dsm_seg_t rbt_dsm_segs[RBT_DSM_MAX_SEGS];

bool
dsm_impl_op(dsm_op op, dsm_handle handle, Size request_size,
			void **impl_private, void **mapped_address,
			Size *mapped_size, int elevel)
{
	(void) elevel;

	if (op == DSM_OP_CREATE)
	{
		Size sz = (request_size + (Size) 4095) & ~(Size) 4095;
		if (sz == 0)
			sz = 4096;
		int slot = -1;
		for (int i = 0; i < RBT_DSM_MAX_SEGS; i++)
		{
			if (!rbt_dsm_segs[i].in_use)
			{
				slot = i;
				break;
			}
		}
		if (slot < 0)
			return false;
		void *p = mmap(NULL, sz, PROT_READ | PROT_WRITE,
					   MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
		if (p == MAP_FAILED)
			return false;
		memset(p, 0, sz);
		rbt_dsm_segs[slot].in_use = true;
		rbt_dsm_segs[slot].handle = handle;
		rbt_dsm_segs[slot].addr = p;
		rbt_dsm_segs[slot].size = sz;
		if (impl_private)
			*impl_private = p;
		if (mapped_address)
			*mapped_address = p;
		if (mapped_size)
			*mapped_size = sz;
		return true;
	}

	if (op == DSM_OP_ATTACH)
	{
		for (int i = 0; i < RBT_DSM_MAX_SEGS; i++)
		{
			if (rbt_dsm_segs[i].in_use && rbt_dsm_segs[i].handle == handle)
			{
				if (impl_private)
					*impl_private = rbt_dsm_segs[i].addr;
				if (mapped_address)
					*mapped_address = rbt_dsm_segs[i].addr;
				if (mapped_size)
					*mapped_size = rbt_dsm_segs[i].size;
				return true;
			}
		}
		return false;
	}

	if (op == DSM_OP_DETACH)
	{
		if (mapped_address)
			*mapped_address = NULL;
		if (mapped_size)
			*mapped_size = 0;
		return true;
	}

	if (op == DSM_OP_DESTROY)
	{
		for (int i = 0; i < RBT_DSM_MAX_SEGS; i++)
		{
			if (rbt_dsm_segs[i].in_use && rbt_dsm_segs[i].handle == handle)
			{
				(void) munmap(rbt_dsm_segs[i].addr, rbt_dsm_segs[i].size);
				rbt_dsm_segs[i].in_use = false;
				rbt_dsm_segs[i].addr = NULL;
				rbt_dsm_segs[i].size = 0;
				break;
			}
		}
		if (impl_private)
			*impl_private = NULL;
		if (mapped_address)
			*mapped_address = NULL;
		if (mapped_size)
			*mapped_size = 0;
		return true;
	}

	return false;
}

void
dsm_impl_pin_segment(dsm_handle handle, void *impl_private,
					 void **impl_private_pm_handle)
{
	(void) handle;
	(void) impl_private;
	(void) impl_private_pm_handle;
}

void
dsm_impl_unpin_segment(dsm_handle handle, void **impl_private)
{
	(void) handle;
	(void) impl_private;
}
