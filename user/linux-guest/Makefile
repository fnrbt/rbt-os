CC      := cc
CFLAGS  := -std=c11 -O2 -Wall -Wextra -Werror -pedantic
SANFLAGS := -std=c11 -O1 -g -Wall -Wextra -Werror -pedantic -fsanitize=address,undefined -fno-omit-frame-pointer

PROTO   := rbt_vsock_proto.h
BINS    := rbt_wl_shim rbt_portal_shim rbt-system-linux-agent rbt_guest_probe test_linux_guest test_wl_dmabuf
ASAN_BIN := test_linux_guest_asan

SHIM_SRCS := rbt_wl_shim.c rbt_portal_shim.c rbt_system_linux_agent.c

.PHONY: all test test-podman asan clean

all: $(BINS)

rbt_wl_shim: rbt_wl_shim.c $(PROTO)
	$(CC) $(CFLAGS) $< -o $@

rbt_portal_shim: rbt_portal_shim.c rbt_paste.h $(PROTO)
	$(CC) $(CFLAGS) $< -o $@

rbt-system-linux-agent: rbt_system_linux_agent.c $(PROTO)
	$(CC) $(CFLAGS) $< -o $@

rbt_guest_probe: rbt_guest_probe.c $(PROTO)
	$(CC) $(CFLAGS) $< -o $@

test_linux_guest: test_linux_guest.c $(SHIM_SRCS) rbt_paste.h $(PROTO)
	$(CC) $(CFLAGS) -DRBT_NO_MAIN test_linux_guest.c $(SHIM_SRCS) -o $@

# Includes rbt_wl_shim.c directly (and defines RBT_NO_MAIN itself).
test_wl_dmabuf: test_wl_dmabuf.c rbt_wl_shim.c $(PROTO)
	$(CC) $(CFLAGS) $< -o $@

test: test_linux_guest test_wl_dmabuf
	./test_linux_guest
	./test_wl_dmabuf

test-podman: rbt-system-linux-agent
	dotnet fsi --define:HOST_TEST ../../scripts/test_linux_podman.fsx "$(CURDIR)/rbt-system-linux-agent"

asan: test_linux_guest.c $(SHIM_SRCS) rbt_paste.h $(PROTO)
	$(CC) $(SANFLAGS) -DRBT_NO_MAIN test_linux_guest.c $(SHIM_SRCS) -o $(ASAN_BIN)
	ASAN_OPTIONS=detect_leaks=1:halt_on_error=1 UBSAN_OPTIONS=print_stacktrace=1:halt_on_error=1 ./$(ASAN_BIN)

clean:
	rm -f $(BINS) $(ASAN_BIN) *.o
