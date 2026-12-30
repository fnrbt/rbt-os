"""Real Linux x86_64 futex/clock backend for RBT, and the Vulkan fence wait proof.

install(root) must precede any fence wait; check(vk, device, queue) then proves
that waits time out and wake through this kernel-backed host.
"""

from collections import Counter
import ctypes
import errno
import os
from pathlib import Path
import threading
import time
import traceback

SYS_FUTEX = 202
FUTEX_WAIT_PRIVATE = 128
FUTEX_WAKE_PRIVATE = 129
SHORT_NS = 1_000_000
LONG_NS = 2_000_000_000

Ptr, U32, U64 = ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint64
GetErrno = ctypes.CFUNCTYPE(Ptr, Ptr)
FutexWait = ctypes.CFUNCTYPE(ctypes.c_int, Ptr, Ptr, U32, U64)
FutexWake = ctypes.CFUNCTYPE(ctypes.c_int64, Ptr, Ptr, U32)
ClockNow = ctypes.CFUNCTYPE(ctypes.c_int, Ptr, ctypes.POINTER(U64))


class Timespec(ctypes.Structure):
    _fields_ = [("tv_sec", ctypes.c_int64), ("tv_nsec", ctypes.c_int64)]


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


class Host:
    def __init__(self):
        self.local = threading.local()
        self.cells = []  # native code may keep a cell pointer past thread exit
        self.lock = threading.Lock()
        self.counts = Counter()
        self.failures = []
        self.blocked = None  # (native thread id, futex word) of the watched waiter
        self.syscall = ctypes.CDLL(None, use_errno=True).syscall
        self.syscall.argtypes = [ctypes.c_long, Ptr, ctypes.c_long, ctypes.c_ulong,
                                 ctypes.POINTER(Timespec), Ptr, ctypes.c_ulong]
        self.syscall.restype = ctypes.c_long
        self.callbacks = {
            1: GetErrno(self.get_errno),
            6: FutexWait(self.futex_wait),
            7: FutexWake(self.futex_wake),
            8: ClockNow(self.clock_now_ns),
        }
        self.backend = (U64 * 20)()
        for slot, callback in self.callbacks.items():
            self.backend[slot] = ctypes.cast(callback, Ptr).value

    def cell(self):
        if not hasattr(self.local, "cell"):
            self.local.cell = ctypes.c_int(0)
            self.cells.append(self.local.cell)
        return self.local.cell

    def count(self, name, amount=1):
        with self.lock:
            self.counts[name] += amount

    def snapshot(self):
        with self.lock:
            return self.counts.copy()

    def fail(self, code):
        self.cell().value = code
        return -1

    def broken(self):
        # ctypes turns an escaped exception into 0, which would mean success.
        self.failures.append(traceback.format_exc())
        return self.fail(errno.EIO)

    def verify(self):
        require(not self.failures, "host callback failed:\n" + "\n".join(self.failures))

    def get_errno(self, _user):
        return ctypes.addressof(self.cell())

    def futex_wait(self, _user, word, expected, ns):
        try:
            timeout = Timespec(*divmod(ns, 1_000_000_000))
            self.count("wait_calls")
            entered = getattr(self.local, "entered", None)
            if entered is not None:
                self.blocked = threading.get_native_id(), word
                entered.set()
            if self.syscall(SYS_FUTEX, word, FUTEX_WAIT_PRIVATE, expected,
                            ctypes.byref(timeout), None, 0) == 0:
                self.count("wait_woken")
                return 0
            code = ctypes.get_errno()
            self.count("wait_timeout" if code == errno.ETIMEDOUT else "wait_other")
            return self.fail(code)
        except BaseException:
            return self.broken()

    def futex_wake(self, _user, word, max_wake):
        try:
            # The kernel takes a signed count.
            woken = self.syscall(SYS_FUTEX, word, FUTEX_WAKE_PRIVATE,
                                 min(max_wake, 0x7FFFFFFF), None, None, 0)
            if woken < 0:
                return self.fail(ctypes.get_errno())
            self.count("wake_calls")
            self.count("threads_woken", woken)
            return woken
        except BaseException:
            return self.broken()

    def clock_now_ns(self, _user, out):
        try:
            out[0] = time.monotonic_ns()
            self.count("clock_calls")
            return 0
        except BaseException:
            return self.broken()


# The library retains the backend, so it lives as long as the process.
HOST = None


def install(root: ctypes.CDLL) -> None:
    global HOST
    require(HOST is None, "wait host is already installed")
    HOST = Host()
    root.rbt_env_start.argtypes = [Ptr, ctypes.c_int64]
    root.rbt_env_start.restype = ctypes.c_int64
    result = root.rbt_env_start(ctypes.addressof(HOST.backend), 0)
    HOST.verify()
    require(result == 0, f"rbt_env_start: {result}")


def await_kernel_block(host):
    """Return once the watched thread is asleep in its futex syscall.

    The entry event fires just before the syscall; signaling in that gap would
    let the wait end with EAGAIN and prove nothing about the wake.
    """
    tid, word = host.blocked
    path = Path(f"/proc/self/task/{tid}/syscall")
    deadline = time.monotonic() + 1
    while time.monotonic() < deadline:
        fields = path.read_text().split()  # just "running" unless blocked
        if len(fields) > 3 and int(fields[0]) == SYS_FUTEX \
                and int(fields[1], 16) == word \
                and int(fields[2], 16) == FUTEX_WAIT_PRIVATE:
            return
        os.sched_yield()
    raise RuntimeError("fence waiter never blocked in the kernel")


def check(vk, device, queue) -> None:
    # Raw entry points: the wrappers raise on VK_TIMEOUT.
    from vulkan._vulkan import ffi, lib

    host = HOST
    require(host is not None, "install() has not run")
    fences = []
    waiter = None

    def create(flags):
        info = vk.VkFenceCreateInfo(
            sType=vk.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO, flags=flags)
        fences.append(vk.vkCreateFence(device, info, None))
        return fences[-1]

    try:
        signaled, unsignaled = create(vk.VK_FENCE_CREATE_SIGNALED_BIT), create(0)
        both = ffi.new("VkFence[]", [signaled, unsignaled])
        one = ffi.new("VkFence[]", [unsignaled])

        before = host.snapshot()
        result = lib.vkWaitForFences(device, 2, both, vk.VK_FALSE, LONG_NS)
        after = host.snapshot()
        host.verify()
        require(result == vk.VK_SUCCESS, f"wait-any returned {result}")
        require(after["wait_calls"] == before["wait_calls"],
                "wait-any blocked despite a signaled fence")

        before = after
        start = time.monotonic_ns()
        result = lib.vkWaitForFences(device, 2, both, vk.VK_TRUE, SHORT_NS)
        elapsed = time.monotonic_ns() - start
        after = host.snapshot()
        host.verify()
        require(result == vk.VK_TIMEOUT, f"wait-all returned {result}")
        require(elapsed >= SHORT_NS, f"wait-all timed out early, after {elapsed} ns")
        require(after["clock_calls"] > before["clock_calls"], "wait-all read no clock")
        require(after["wait_timeout"] > before["wait_timeout"],
                "wait-all did not time out in a real futex")

        entered = threading.Event()
        results, errors = [], []

        def wait():
            try:
                host.local.entered = entered
                results.append(lib.vkWaitForFences(device, 1, one, vk.VK_TRUE, LONG_NS))
            except BaseException as error:
                errors.append(error)

        before = after
        # A daemon, so a stuck wait fails the test instead of hanging exit.
        waiter = threading.Thread(target=wait, name="fence-waiter", daemon=True)
        waiter.start()
        reached = entered.wait(5)
        host.verify()
        require(reached, f"waiter never entered futex_wait: {results} {errors}")
        await_kernel_block(host)
        vk.vkQueueSubmit(queue, 0, None, unsignaled)
        waiter.join(5)
        require(not waiter.is_alive(), "fence waiter did not finish")
        after = host.snapshot()
        host.verify()
        if errors:
            raise errors[0]
        require(results == [vk.VK_SUCCESS], f"threaded wait returned {results}")
        require(lib.vkGetFenceStatus(device, unsignaled) == vk.VK_SUCCESS,
                "submitted fence is not signaled")
        for name in ("wake_calls", "threads_woken", "wait_woken"):
            require(after[name] > before[name], f"no real futex {name} from the submit")
    finally:
        if waiter is not None and waiter.ident is not None:
            waiter.join(5)
        # Destroying a fence that is still being waited on is invalid.
        if waiter is None or not waiter.is_alive():
            for fence in fences:
                vk.vkDestroyFence(device, fence, None)
    host.verify()
    print(f"fence waits: {dict(host.snapshot())}")
