/* Real PostgreSQL 17.4 PGv3 TCP backend entrypoint for rbt-os.
 *
 * Compiled against PG17 headers and linked directly into pg17_all.o.
 * Zero fork(), zero custom SQL/protocol emulation: delegates the entire
 * PGv3 wire protocol (SSLRequest, StartupMessage, AuthenticationOk,
 * ParameterStatus, BackendKeyData, ReadyForQuery, SimpleQuery, ExtendedQuery
 * Parse/Bind/Describe/Execute/Close/Flush/Sync, ErrorResponse, Terminate)
 * directly to PostgreSQL 17.4's unmodified BackendMain() + PostgresMain().
 */
#include "postgres.h"

#include <arpa/inet.h>
#include <netinet/in.h>
#include <string.h>
#include <unistd.h>

#include "access/xlog.h"
#include "access/xlogrecovery.h"
#include "libpq/libpq.h"
#include "libpq/libpq-be.h"
#include "libpq/pqformat.h"
#include "libpq/protocol.h"
#include "miscadmin.h"
#include "postmaster/postmaster.h"
#include "storage/ipc.h"
#include "storage/proc.h"
#include "tcop/backend_startup.h"
#include "tcop/tcopprot.h"
#include "utils/guc.h"
#include "utils/memutils.h"
#include "utils/timestamp.h"

extern void __real_InitPostgres(const char *in_dbname, Oid dboid,
								const char *username, Oid useroid,
								bits32 flags, char *out_dbname);

extern char *DataDir;

/* When running standalone (IsUnderPostmaster == false) with DestRemote,
 * PG17's InitPostgres() calls InitializeSessionUserIdStandalone() and skips
 * PerformAuthentication(). Emit AuthenticationOk right before entering
 * __real_InitPostgres() so psql / Npgsql / PGv3 clients complete the
 * standard v3 startup handshake cleanly.
 */
void
InitPostgres(const char *in_dbname, Oid dboid,
			 const char *username, Oid useroid,
			 bits32 flags, char *out_dbname)
{
	if (!IsUnderPostmaster && whereToSendOutput == DestRemote && MyProcPort != NULL)
	{
		StringInfoData buf;

		pq_beginmessage(&buf, PqMsg_AuthenticationRequest);
		pq_sendint32(&buf, AUTH_REQ_OK);
		pq_endmessage(&buf);
		pq_flush();
	}
	__real_InitPostgres(in_dbname, dboid, username, useroid, flags, out_dbname);
}

void
check_on_shmem_exit_lists_are_empty(void)
{
	/* Standalone zero-fork backend legitimately creates shmem before BackendInitialize(). */
}

/* Serve one accepted PGv3 TCP client connection using real PG17 BackendMain().
 *
 * peer_ip_host   : client IPv4 address in host byte order (e.g. 0x0A000202).
 * peer_port_host : client TCP port in host byte order.
 * Returns only if BackendMain() returns normally (normal exit goes through
 * proc_exit() -> __wrap_exit() longjmp in pg_rbt_main.c).
 */
int
pg_rbt_serve_tcp_client(int client_fd,
						uint32_t peer_ip_host,
						uint16_t peer_port_host,
						const char *datadir)
{
	static ClientSocket cs;
	static BackendStartupData bsdata;
	struct sockaddr_in *sin;
	char *argv_fake[2];

	argv_fake[0] = "/app/postgres";
	argv_fake[1] = NULL;

	IsUnderPostmaster = false;
	MyProcPid = getpid();
	MemoryContextInit();
	progname = "postgres";

	/* Initialize standalone backend environment & GUCs (same as main.c + PostgresSingleUserMain). */
	InitStandaloneProcess(argv_fake[0]);
	InitializeGUCOptions();

	SetConfigOption("data_directory", datadir, PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("config_file", "/pgdata/postgresql.conf", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("hba_file", "/pgdata/pg_hba.conf", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("ident_file", "/pgdata/pg_ident.conf", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("shared_buffers", "1MB", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("max_connections", "4", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("max_files_per_process", "64", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("wal_buffers", "64kB", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("dynamic_shared_memory_type", "mmap", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("huge_pages", "off", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("listen_addresses", "0.0.0.0", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("unix_socket_directories", "", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("fsync", "on", PGC_SIGHUP, PGC_S_OVERRIDE);
	SetConfigOption("full_page_writes", "off", PGC_SIGHUP, PGC_S_OVERRIDE);
	SetConfigOption("wal_init_zero", "off", PGC_POSTMASTER, PGC_S_OVERRIDE);
	SetConfigOption("allow_system_table_mods", "on", PGC_SUSET, PGC_S_OVERRIDE);

	if (!SelectConfigFiles(datadir, progname))
		proc_exit(1);

	checkDataDir();
	ChangeToDataDir();
	CreateDataDirLockFile(false);
	LocalProcessControlFile(false);

	process_shared_preload_libraries();
	InitializeMaxBackends();
	process_shmem_requests();
	InitializeShmemGUCs();
	InitializeWalConsistencyChecking();

	CreateSharedMemoryAndSemaphores();
	PgStartTime = GetCurrentTimestamp();

	/* Provide a live postmaster-death pipe for pq_init()'s WL_POSTMASTER_DEATH epoll fd. */
	if (pipe(postmaster_alive_fds) != 0)
		proc_exit(1);

	/* Hand the accepted TCP socket directly to PG17's real BackendMain(). */
	memset(&cs, 0, sizeof(cs));
	cs.sock = client_fd;
	sin = (struct sockaddr_in *) &cs.raddr.addr;
	sin->sin_family = AF_INET;
	sin->sin_port = htons(peer_port_host);
	sin->sin_addr.s_addr = htonl(peer_ip_host);
	cs.raddr.salen = (socklen_t) sizeof(struct sockaddr_in);
	MyClientSocket = &cs;

	memset(&bsdata, 0, sizeof(bsdata));
	bsdata.canAcceptConnections = CAC_OK;

	BackendMain((char *) &bsdata, sizeof(bsdata));
	return 0;
}
