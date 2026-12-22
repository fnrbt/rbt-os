CC      := cc
CFLAGS  := -std=c11 -O2 -Wall -Wextra -Werror -pedantic
SANFLAGS := -std=c11 -O1 -g -Wall -Wextra -Werror -pedantic -fsanitize=address,undefined -fno-omit-frame-pointer

PROTO   := rbt_vsock_proto.h
BINS    := rbt_wl_shim rbt_portal_shim rbt_cokernel_agent rbt_guest_probe test_linux_guest
ASAN_BIN := test_linux_guest_asan

SHIM_SRCS := rbt_wl_shim.c rbt_portal_shim.c rbt_cokernel_agent.c

.PHONY: all test asan clean

all: $(BINS)

rbt_wl_shim: rbt_wl_shim.c $(PROTO)
	$(CC) $(CFLAGS) $< -o $@

rbt_portal_shim: rbt_portal_shim.c $(PROTO)
	$(CC) $(CFLAGS) $< -o $@

rbt_cokernel_agent: rbt_cokernel_agent.c $(PROTO)
	$(CC) $(CFLAGS) $< -o $@

rbt_guest_probe: rbt_guest_probe.c $(PROTO)
	$(CC) $(CFLAGS) $< -o $@

test_linux_guest: test_linux_guest.c $(SHIM_SRCS) $(PROTO)
	$(CC) $(CFLAGS) -DRBT_NO_MAIN test_linux_guest.c $(SHIM_SRCS) -o $@

test: test_linux_guest
	./test_linux_guest

asan: test_linux_guest.c $(SHIM_SRCS) $(PROTO)
	$(CC) $(SANFLAGS) -DRBT_NO_MAIN test_linux_guest.c $(SHIM_SRCS) -o $(ASAN_BIN)
	ASAN_OPTIONS=detect_leaks=1:halt_on_error=1 UBSAN_OPTIONS=print_stacktrace=1:halt_on_error=1 ./$(ASAN_BIN)

clean:
	rm -f $(BINS) $(ASAN_BIN) *.o
