#!/usr/bin/env python3
"""engine_windows_vm.sh against the real `b vm hold` in a private slot directory; no guest."""
import fcntl
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time
import unittest

HELPER = Path(__file__).resolve().with_name("engine_windows_vm.sh")


def wait_for(check, seconds=20):
    """The first true result of check(), or its last false one after the deadline."""
    end = time.monotonic() + seconds
    while not (result := check()) and time.monotonic() < end:
        time.sleep(0.05)
    return result


class EngineWindowsVm(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="engine-vm-")
        self.addCleanup(temporary.cleanup)
        self.dir = Path(temporary.name)
        self.slots = self.dir / "vm"
        self.slots.mkdir()

    def launch(self, weight, *command):
        # Nothing is inherited, so no outer slot, pin or limit applies. Priority 1
        # keeps a wave gate running in this tree from holding the request back.
        env = {"PATH": f"{Path(sys.executable).parent}:/usr/bin:/bin", "HOME": str(self.dir),
               "B_STORE": str(self.dir / "store"), "B_VM_DIR": str(self.slots),
               "B_BUILD_SLOT_DIR": str(self.dir / "build"),
               "B_VM_SLOTS": "2", "B_STRICT": "1", "B_VM_PRIO": "1"}
        with open(self.dir / "out", "wb") as out, open(self.dir / "err", "wb") as err:
            child = subprocess.Popen(["/bin/bash", str(HELPER), weight, "1234", "5", *command],
                                     stdin=subprocess.PIPE, stdout=out, stderr=err,
                                     env=env, cwd=self.dir, start_new_session=True)
        self.addCleanup(self.stop, child)
        return child

    def stop(self, child):
        if child.poll() is None:
            os.killpg(child.pid, signal.SIGKILL)
            child.wait(timeout=10)
        child.stdin.close()
        # The holder has its own session and leaves within a second of the child.
        if not wait_for(lambda: not self.holders(), 10):
            for record in self.holders():
                os.kill(record["owner"], signal.SIGKILL)
            self.fail("the slot holder outlived the child")

    def holders(self):
        """Records whose owner still runs; b itself drops the others lazily."""
        found = []
        for path in (self.slots / "holders").glob("*.json"):
            try:
                record = json.loads(path.read_text())
                os.kill(record["owner"], 0)
            except (FileNotFoundError, ProcessLookupError):
                continue
            found.append(record)
        return found

    def locked(self, name):
        with open(self.slots / name) as file:
            try:
                fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                return True
        return False

    def errors(self):
        return (self.dir / "err").read_text()

    def test_command_keeps_pid_and_slot_until_exit(self):
        name = "a  $(false) *"
        (self.dir / name).write_text("done\n")
        command = ["/bin/cat", "-", name]
        child = self.launch("2", *command)
        cmdline = Path(f"/proc/{child.pid}/cmdline")
        expected = b"".join(os.fsencode(arg) + b"\0" for arg in command)
        wait_for(lambda: child.poll() is not None or cmdline.read_bytes() == expected, 30)
        self.assertIsNone(child.poll(), self.errors())
        self.assertEqual(cmdline.read_bytes(), expected, self.errors())

        # b's background holder writes its record just after b reports admission.
        records = wait_for(self.holders)
        self.assertEqual(len(records), 1)
        record = records[0]
        self.assertEqual({key: record.get(key) for key in ("pid", "weight", "mem", "kvm", "tag")},
                         {"pid": child.pid, "weight": 2, "mem": 1234, "kvm": True,
                          "tag": "engine-screen"})
        locks = ("slot.0", "slot.1", "kvm.0")
        self.assertEqual([self.locked(lock) for lock in locks], [True] * 3)

        # The holder polls each second: it must outlast a poll while the child lives.
        time.sleep(1.5)
        self.assertEqual([held["owner"] for held in self.holders()], [record["owner"]])
        self.assertEqual([self.locked(lock) for lock in locks], [True] * 3)

        child.stdin.close()
        self.assertEqual(child.wait(timeout=10), 0, self.errors())
        self.assertEqual((self.dir / "out").read_text(), "done\n")
        self.assertTrue(wait_for(lambda: not self.holders()
                                 and not any(self.locked(lock) for lock in locks), 10))

    def refused(self, weight, reason):
        child = self.launch(weight, "/bin/touch", str(self.dir / "ran"))
        self.assertNotEqual(child.wait(timeout=30), 0)
        self.assertIn(reason, self.errors())
        self.assertFalse((self.dir / "ran").exists())

    def test_unavailable_queue_does_not_run_command(self):
        (self.slots / "waiters").write_text("")
        self.refused("2", "running without a slot")    # b's own message; it exits 0

    def test_unavailable_kvm_slot_does_not_run_command(self):
        (self.slots / "kvm.0").mkdir()
        self.refused("2", "running without a slot")

    def test_failed_hold_does_not_run_command(self):
        self.refused("many", "b vm hold failed")


if __name__ == "__main__":
    unittest.main()
