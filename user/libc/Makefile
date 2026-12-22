CC      ?= gcc
CFLAGS  := -std=c11 -O2 -Wall -Wextra -Werror -pedantic
SANFLAGS := -fsanitize=address,undefined -fno-omit-frame-pointer -g

LIB_SRC := rbt_posix.c
NET_SRC := rbt_posix_net.c
ADAPTER_SRC := rbt_posix_pal_adapter.c
DL_SRC := rbt_dl.c
DL_PAL_SRC := rbt_dl_pal.c
SIG_SRC := rbt_posix_sig.c
TEST_SRC := test_posix_libc.c
TEST_NET_SRC := test_posix_net.c
TEST_PAL_SRC := test_posix_pal_adapter.c
TEST_DL_SRC := test_dl.c
TEST_DL_PAL_SRC := test_dl_pal.c
TEST_SIG_SRC := test_posix_sig.c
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
ADAPTER_OBJ := rbt_posix_pal_adapter.o
DL_PAL_OBJ := rbt_dl_pal.o
SIG_OBJ := rbt_posix_sig.o

.PHONY: all test test-asan test-pal-obj check clean

all: $(BIN) $(BIN_NET) $(BIN_PAL) $(BIN_DL) $(BIN_DL_PAL) $(BIN_SIG)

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

test-pal-obj: $(ADAPTER_SRC) $(DL_PAL_SRC) $(SIG_SRC) rbt_posix.h rbt_posix_pal_adapter.h rbt_dl.h rbt_dl_pal.h rbt_posix_sig.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) -c $(ADAPTER_SRC) -o $(ADAPTER_OBJ)
	$(CC) $(CFLAGS) -c $(DL_PAL_SRC) -o $(DL_PAL_OBJ)
	$(CC) $(CFLAGS) -c $(SIG_SRC) -o $(SIG_OBJ)

test: $(BIN) $(BIN_NET) $(BIN_PAL) $(BIN_DL) $(BIN_DL_PAL) $(BIN_SIG)
	./$(BIN)
	./$(BIN_NET)
	./$(BIN_PAL)
	./$(BIN_DL)
	./$(BIN_DL_PAL)
	./$(BIN_SIG)

test-asan: $(BIN_SAN) $(BIN_NET_SAN) $(BIN_PAL_SAN) $(BIN_DL_SAN) $(BIN_DL_PAL_SAN) $(BIN_SIG_SAN)
	./$(BIN_SAN)
	./$(BIN_NET_SAN)
	./$(BIN_PAL_SAN)
	./$(BIN_DL_SAN)
	./$(BIN_DL_PAL_SAN)
	./$(BIN_SIG_SAN)

check: test test-asan test-pal-obj

clean:
	rm -f $(BIN) $(BIN_SAN) $(BIN_NET) $(BIN_NET_SAN) $(BIN_PAL) $(BIN_PAL_SAN) $(BIN_DL) $(BIN_DL_SAN) $(BIN_DL_PAL) $(BIN_DL_PAL_SAN) $(BIN_SIG) $(BIN_SIG_SAN) $(ADAPTER_OBJ) $(DL_PAL_OBJ) $(SIG_OBJ)
