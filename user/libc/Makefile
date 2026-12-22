CC      ?= gcc
CFLAGS  := -std=c11 -O2 -Wall -Wextra -Werror -pedantic
SANFLAGS := -fsanitize=address,undefined -fno-omit-frame-pointer -g

LIB_SRC := rbt_posix.c
ADAPTER_SRC := rbt_posix_pal_adapter.c
TEST_SRC := test_posix_libc.c
TEST_PAL_SRC := test_posix_pal_adapter.c
BIN := test_posix_libc
BIN_SAN := test_posix_libc_asan
BIN_PAL := test_posix_pal_adapter
BIN_PAL_SAN := test_posix_pal_adapter_asan
ADAPTER_OBJ := rbt_posix_pal_adapter.o

.PHONY: all test test-asan test-pal-obj check clean

all: $(BIN) $(BIN_PAL)

$(BIN): $(LIB_SRC) $(TEST_SRC) rbt_posix.h
	$(CC) $(CFLAGS) $(LIB_SRC) $(TEST_SRC) -o $(BIN)

$(BIN_SAN): $(LIB_SRC) $(TEST_SRC) rbt_posix.h
	$(CC) $(CFLAGS) $(SANFLAGS) $(LIB_SRC) $(TEST_SRC) -o $(BIN_SAN)

$(BIN_PAL): $(LIB_SRC) $(ADAPTER_SRC) $(TEST_PAL_SRC) rbt_posix.h rbt_posix_pal_adapter.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(ADAPTER_SRC) $(TEST_PAL_SRC) -o $(BIN_PAL)

$(BIN_PAL_SAN): $(LIB_SRC) $(ADAPTER_SRC) $(TEST_PAL_SRC) rbt_posix.h rbt_posix_pal_adapter.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) $(SANFLAGS) -DRBT_PAL_HOST_MOCK $(LIB_SRC) $(ADAPTER_SRC) $(TEST_PAL_SRC) -o $(BIN_PAL_SAN)

test-pal-obj: $(ADAPTER_SRC) rbt_posix.h rbt_posix_pal_adapter.h ../dotnet-pal/rbt_pal.h
	$(CC) $(CFLAGS) -c $(ADAPTER_SRC) -o $(ADAPTER_OBJ)

test: $(BIN) $(BIN_PAL)
	./$(BIN)
	./$(BIN_PAL)

test-asan: $(BIN_SAN) $(BIN_PAL_SAN)
	./$(BIN_SAN)
	./$(BIN_PAL_SAN)

check: test test-asan test-pal-obj

clean:
	rm -f $(BIN) $(BIN_SAN) $(BIN_PAL) $(BIN_PAL_SAN) $(ADAPTER_OBJ)
