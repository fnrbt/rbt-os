CC      ?= gcc
CFLAGS  := -std=c11 -O2 -Wall -Wextra -Werror -pedantic
SANFLAGS := -fsanitize=address,undefined -fno-omit-frame-pointer -g

LIB_SRC := rbt_posix.c
TEST_SRC := test_posix_libc.c
BIN := test_posix_libc
BIN_SAN := test_posix_libc_asan

.PHONY: all test test-asan check clean

all: $(BIN)

$(BIN): $(LIB_SRC) $(TEST_SRC) rbt_posix.h
	$(CC) $(CFLAGS) $(LIB_SRC) $(TEST_SRC) -o $(BIN)

$(BIN_SAN): $(LIB_SRC) $(TEST_SRC) rbt_posix.h
	$(CC) $(CFLAGS) $(SANFLAGS) $(LIB_SRC) $(TEST_SRC) -o $(BIN_SAN)

test: $(BIN)
	./$(BIN)

test-asan: $(BIN_SAN)
	./$(BIN_SAN)

check: test test-asan

clean:
	rm -f $(BIN) $(BIN_SAN)
