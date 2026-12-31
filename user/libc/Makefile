CC      ?= gcc
CFLAGS  := -std=c11 -O2 -Wall -Wextra -Werror -pedantic
SANFLAGS := -fsanitize=address,undefined -fno-omit-frame-pointer -g

LIB_SRC := rbt_posix.c
NET_SRC := rbt_posix_net.c
ADAPTER_SRC := rbt_posix_pal_adapter.c
DL_SRC := rbt_dl.c
DL_PAL_SRC := rbt_dl_pal.c
SIG_SRC := rbt_posix_sig.c
GLOBAL_SRC := rbt_posix_global.c
BRIDGE_SRC := rbt_musl_bridge.c
MUSL_DL_SRC := rbt_musl_dl.c
TEST_SRC := test_posix_libc.c
TEST_NET_SRC := test_posix_net.c
TEST_PAL_SRC := test_posix_pal_adapter.c
TEST_DL_SRC := test_dl.c
TEST_DL_PAL_SRC := test_dl_pal.c
TEST_SIG_SRC := test_posix_sig.c
TEST_HDR_SRC := test_posix_headers.c
TEST_BRIDGE_SRC := test_musl_bridge.c
TEST_MUSL_DL_SRC := test_musl_dl.c
TEST_ZC_SRC := test_zerocopy_ring.c
BIN := test_posix_libc
BIN_SAN := test_posix_libc_asan
BIN_NET := test_posix_net
BIN_NET_SAN := test_posix_net_asan
BIN_PAL := test_posix_pal_adapter
BIN_PAL_SAN := test_posix_pal_adapter_asan
BIN_DL := test_dl
BIN_DL_SAN := test_dl_asan
BIN_DL_PAL := test_dl_pal
BIN_DL_PAL_SAN := test_dl_pal_asan
BIN_SIG := test_posix_sig
BIN_SIG_SAN := test_posix_sig_asan
BIN_HDR := test_posix_headers
BIN_HDR_SAN := test_posix_headers_asan
BIN_BRIDGE := test_musl_bridge
BIN_BRIDGE_SAN := test_musl_bridge_asan
BIN_MUSL_DL := test_musl_dl
BIN_MUSL_DL_SAN := test_musl_dl_asan
BIN_ZC := test_zerocopy_ring
ADAPTER_OBJ := rbt_posix_pal_adapter.o
DL_PAL_OBJ := rbt_dl_pal.o
SIG_OBJ := rbt_posix_sig.o
GLOBAL_OBJ := rbt_posix_global.o
BRIDGE_OBJ := rbt_musl_bridge.o
MUSL_DL_OBJ := rbt_musl_dl.o
HDR_TEST_OBJ := test_posix_headers.o
HDR_TEST_SAN_OBJ := test_posix_headers_asan.o
POSIX_HDRS := include/errno.h include/unistd.h include/fcntl.h include/sys/stat.h \
	include/sys/socket.h include/netinet/in.h include/arpa/inet.h include/netdb.h \
	include/poll.h include/sys/epoll.h include/dlfcn.h include/signal.h include/pthread.h

.PHONY: all test test-asan test-pal-obj check clean

all: $(BIN) $(BIN_NET) $(BIN_PAL) $(BIN_DL) $(BIN_DL_PAL) $(BIN_SIG) $(BIN_HDR) $(BIN_BRIDGE) $(BIN_MUSL_DL) $(BIN_ZC)

$(BIN): $(LIB_SRC) $(TEST_SRC) rbt_posix.h
	$(CC) $(CFLAGS) $(LIB_SRC) $(TEST_SRC) -o $(BIN)

$(BIN_SAN): $(LIB_SRC) $(TEST_SRC) rbt_posix.h
	$(CC) $(CFLAGS) $(SANFLAGS) $(LIB_SRC) $(TEST_SRC) -o $(BIN_SAN)

$(BIN_NET): $(LIB_SRC) $(NET_SRC) $(TEST_NET_SRC) rbt_posix.h rbt_posix_net.h
	$(CC) $(CFLAGS) $(LIB_SRC) $(NET_SRC) $(TEST_NET_SRC) -o $(BIN_NET)

$(BIN_NET_SAN): $(LIB_SRC) $(NET_SRC) $(TEST_NET_SRC) rbt_posix.h rbt_posix_net.h
	$(CC) $(CFLAGS) $(SANFLAGS) $(LIB_SRC) $(NET_SRC) $(TEST_NET_SRC) -o $(BIN_NET_SAN)

$(BIN_PAL): $(LIB_SRC) $(ADAPTER_SRC) $(TEST_PAL_SRC) rbt_posix.h rbt_posix_pal_adapter.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(ADAPTER_SRC) $(TEST_PAL_SRC) -o $(BIN_PAL)

$(BIN_PAL_SAN): $(LIB_SRC) $(ADAPTER_SRC) $(TEST_PAL_SRC) rbt_posix.h rbt_posix_pal_adapter.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) $(SANFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(ADAPTER_SRC) $(TEST_PAL_SRC) -o $(BIN_PAL_SAN)

$(BIN_DL): $(DL_SRC) $(TEST_DL_SRC) rbt_dl.h
	$(CC) $(CFLAGS) $(DL_SRC) $(TEST_DL_SRC) -o $(BIN_DL)

$(BIN_DL_SAN): $(DL_SRC) $(TEST_DL_SRC) rbt_dl.h
	$(CC) $(CFLAGS) $(SANFLAGS) $(DL_SRC) $(TEST_DL_SRC) -o $(BIN_DL_SAN)

$(BIN_DL_PAL): $(LIB_SRC) $(ADAPTER_SRC) $(DL_SRC) $(DL_PAL_SRC) $(TEST_DL_PAL_SRC) rbt_posix.h rbt_posix_pal_adapter.h rbt_dl.h rbt_dl_pal.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(ADAPTER_SRC) $(DL_SRC) $(DL_PAL_SRC) $(TEST_DL_PAL_SRC) -o $(BIN_DL_PAL)

$(BIN_DL_PAL_SAN): $(LIB_SRC) $(ADAPTER_SRC) $(DL_SRC) $(DL_PAL_SRC) $(TEST_DL_PAL_SRC) rbt_posix.h rbt_posix_pal_adapter.h rbt_dl.h rbt_dl_pal.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) $(SANFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(ADAPTER_SRC) $(DL_SRC) $(DL_PAL_SRC) $(TEST_DL_PAL_SRC) -o $(BIN_DL_PAL_SAN)

$(BIN_SIG): $(SIG_SRC) $(TEST_SIG_SRC) rbt_posix_sig.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) -DRBT_PAL_HOST_MOCK $(SIG_SRC) $(TEST_SIG_SRC) -o $(BIN_SIG)

$(BIN_SIG_SAN): $(SIG_SRC) $(TEST_SIG_SRC) rbt_posix_sig.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) $(SANFLAGS) -DRBT_PAL_HOST_MOCK $(SIG_SRC) $(TEST_SIG_SRC) -o $(BIN_SIG_SAN)

$(HDR_TEST_OBJ): $(TEST_HDR_SRC) $(POSIX_HDRS) rbt_posix_global.h
	$(CC) $(CFLAGS) -DRBT_PAL_HOST_MOCK -isystem include -c $(TEST_HDR_SRC) -o $(HDR_TEST_OBJ)

$(HDR_TEST_SAN_OBJ): $(TEST_HDR_SRC) $(POSIX_HDRS) rbt_posix_global.h
	$(CC) $(CFLAGS) $(SANFLAGS) -DRBT_PAL_HOST_MOCK -isystem include -c $(TEST_HDR_SRC) -o $(HDR_TEST_SAN_OBJ)

$(BIN_HDR): $(HDR_TEST_OBJ) $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) rbt_posix_global.h
	$(CC) $(CFLAGS) -DRBT_PAL_HOST_MOCK $(HDR_TEST_OBJ) $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) -o $(BIN_HDR)

$(BIN_HDR_SAN): $(HDR_TEST_SAN_OBJ) $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) rbt_posix_global.h
	$(CC) $(CFLAGS) $(SANFLAGS) -DRBT_PAL_HOST_MOCK $(HDR_TEST_SAN_OBJ) $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) -o $(BIN_HDR_SAN)

$(BIN_BRIDGE): $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) $(BRIDGE_SRC) $(TEST_BRIDGE_SRC) rbt_musl_bridge.h rbt_posix_global.h
	$(CC) $(CFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) $(BRIDGE_SRC) $(TEST_BRIDGE_SRC) -o $(BIN_BRIDGE)

$(BIN_BRIDGE_SAN): $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) $(BRIDGE_SRC) $(TEST_BRIDGE_SRC) rbt_musl_bridge.h rbt_posix_global.h
	$(CC) $(CFLAGS) $(SANFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) $(BRIDGE_SRC) $(TEST_BRIDGE_SRC) -o $(BIN_BRIDGE_SAN)

$(BIN_MUSL_DL): $(LIB_SRC) $(ADAPTER_SRC) $(DL_SRC) $(DL_PAL_SRC) $(MUSL_DL_SRC) $(TEST_MUSL_DL_SRC) rbt_posix.h rbt_posix_pal_adapter.h rbt_dl.h rbt_dl_pal.h rbt_musl_dl.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(ADAPTER_SRC) $(DL_SRC) $(DL_PAL_SRC) $(MUSL_DL_SRC) $(TEST_MUSL_DL_SRC) -o $(BIN_MUSL_DL)

$(BIN_MUSL_DL_SAN): $(LIB_SRC) $(ADAPTER_SRC) $(DL_SRC) $(DL_PAL_SRC) $(MUSL_DL_SRC) $(TEST_MUSL_DL_SRC) rbt_posix.h rbt_posix_pal_adapter.h rbt_dl.h rbt_dl_pal.h rbt_musl_dl.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) $(SANFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(ADAPTER_SRC) $(DL_SRC) $(DL_PAL_SRC) $(MUSL_DL_SRC) $(TEST_MUSL_DL_SRC) -o $(BIN_MUSL_DL_SAN)

$(BIN_ZC): $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) $(BRIDGE_SRC) ../dotnet-pal/rbt_pal.c ../avalonia/rbt_avalonia_shim.c $(TEST_ZC_SRC) rbt_posix.h rbt_posix_net.h ../dotnet-pal/rbt_pal.h ../dotnet-pal/rbt_ring.h ../caps/caps.h
	$(CC) $(CFLAGS) -DRBT_PAL_HOST_MOCK -DRBT_PAL_USE_LIBC_ERRNO $(LIB_SRC) $(NET_SRC) $(ADAPTER_SRC) $(DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) $(BRIDGE_SRC) ../dotnet-pal/rbt_pal.c ../avalonia/rbt_avalonia_shim.c $(TEST_ZC_SRC) -o $(BIN_ZC)

test-pal-obj: $(ADAPTER_SRC) $(DL_PAL_SRC) $(MUSL_DL_SRC) $(SIG_SRC) $(GLOBAL_SRC) $(BRIDGE_SRC) rbt_posix.h rbt_posix_pal_adapter.h rbt_dl.h rbt_dl_pal.h rbt_musl_dl.h rbt_posix_sig.h rbt_posix_global.h rbt_musl_bridge.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) -c $(ADAPTER_SRC) -o $(ADAPTER_OBJ)
	$(CC) $(CFLAGS) -c $(DL_PAL_SRC) -o $(DL_PAL_OBJ)
	$(CC) $(CFLAGS) -c $(MUSL_DL_SRC) -o $(MUSL_DL_OBJ)
	$(CC) $(CFLAGS) -c $(SIG_SRC) -o $(SIG_OBJ)
	$(CC) $(CFLAGS) -c $(GLOBAL_SRC) -o $(GLOBAL_OBJ)
	$(CC) $(CFLAGS) -c $(BRIDGE_SRC) -o $(BRIDGE_OBJ)

test: $(BIN) $(BIN_NET) $(BIN_PAL) $(BIN_DL) $(BIN_DL_PAL) $(BIN_SIG) $(BIN_HDR) $(BIN_BRIDGE) $(BIN_MUSL_DL) $(BIN_ZC)
	./$(BIN)
	./$(BIN_NET)
	./$(BIN_PAL)
	./$(BIN_DL)
	./$(BIN_DL_PAL)
	./$(BIN_SIG)
	./$(BIN_HDR)
	./$(BIN_BRIDGE)
	./$(BIN_MUSL_DL)
	./$(BIN_ZC)

test-asan: $(BIN_SAN) $(BIN_NET_SAN) $(BIN_PAL_SAN) $(BIN_DL_SAN) $(BIN_DL_PAL_SAN) $(BIN_SIG_SAN) $(BIN_HDR_SAN) $(BIN_BRIDGE_SAN) $(BIN_MUSL_DL_SAN)
	./$(BIN_SAN)
	./$(BIN_NET_SAN)
	./$(BIN_PAL_SAN)
	./$(BIN_DL_SAN)
	./$(BIN_DL_PAL_SAN)
	./$(BIN_SIG_SAN)
	./$(BIN_HDR_SAN)
	./$(BIN_BRIDGE_SAN)
	./$(BIN_MUSL_DL_SAN)

check: test test-asan test-pal-obj

clean:
	rm -f $(BIN) $(BIN_SAN) $(BIN_NET) $(BIN_NET_SAN) $(BIN_PAL) $(BIN_PAL_SAN) $(BIN_DL) $(BIN_DL_SAN) $(BIN_DL_PAL) $(BIN_DL_PAL_SAN) $(BIN_SIG) $(BIN_SIG_SAN) $(BIN_HDR) $(BIN_HDR_SAN) $(BIN_BRIDGE) $(BIN_BRIDGE_SAN) $(BIN_MUSL_DL) $(BIN_MUSL_DL_SAN) $(BIN_ZC) $(ADAPTER_OBJ) $(DL_PAL_OBJ) $(MUSL_DL_OBJ) $(SIG_OBJ) $(GLOBAL_OBJ) $(BRIDGE_OBJ) $(HDR_TEST_OBJ) $(HDR_TEST_SAN_OBJ)
