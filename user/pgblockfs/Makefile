CC      ?= gcc
CFLAGS  := -std=c11 -O2 -Wall -Wextra -Werror -pedantic
SANFLAGS := -std=c11 -O1 -g -Wall -Wextra -Werror -pedantic -fsanitize=address,undefined -fno-omit-frame-pointer

.PHONY: all test test-asan check-freestanding clean

all: test_pgblockfs

test_pgblockfs: pgblockfs.c pgblockfs.h test_pgblockfs.c
	$(CC) $(CFLAGS) pgblockfs.c test_pgblockfs.c -o $@

test_pgblockfs_asan: pgblockfs.c pgblockfs.h test_pgblockfs.c
	$(CC) $(SANFLAGS) pgblockfs.c test_pgblockfs.c -o $@

check-freestanding: pgblockfs.c pgblockfs.h
	$(CC) -std=c11 -O2 -ffreestanding -nostdlib -Wall -Wextra -Werror -pedantic -c pgblockfs.c -o pgblockfs_freestanding.o
	rm -f pgblockfs_freestanding.o

test: test_pgblockfs test_pgblockfs_asan check-freestanding
	./test_pgblockfs
	./test_pgblockfs_asan

clean:
	rm -f test_pgblockfs test_pgblockfs_asan pgblockfs_freestanding.o
