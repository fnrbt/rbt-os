"""Ethernet test peer for the ARM64 guest NIC, over a QEMU stream socket.

The launcher owns the AF_UNIX SOCK_STREAM pair, the QEMU process and its
isolation. The child socket's descriptor must be inherited by QEMU.
"""

import secrets
import struct
import time

FRAME_LEN = 60
PAYLOAD_LEN = 46
PEER_MAC = bytes.fromhex("020000000001")
GUEST_MAC = bytes.fromhex("525400123456")
ETHERTYPE = b"\x88\xb5"


def qemu_args(child_socket) -> list[str]:
    return [
        "-netdev",
        f"socket,id=armnet,fd={child_socket.fileno()}",
        "-device",
        f"virtio-net-device,netdev=armnet,mac={GUEST_MAC.hex(':')}",
    ]


def _arm_timeout(sock, deadline):
    left = deadline - time.monotonic()
    if left <= 0:
        raise TimeoutError("network exchange deadline exceeded")
    sock.settimeout(left)


def _recv_exact(sock, deadline, count, what):
    data = bytearray()
    while len(data) < count:
        _arm_timeout(sock, deadline)
        chunk = sock.recv(count - len(data))
        if not chunk:
            raise ConnectionError(f"QEMU closed the link before the complete {what}")
        data += chunk
    return bytes(data)


def _expect_frame(sock, deadline, what, payload):
    (length,) = struct.unpack("!I", _recv_exact(sock, deadline, 4, what))
    if length != FRAME_LEN:
        raise ValueError(f"{what}: frame length {length}, expected {FRAME_LEN}")
    expected = PEER_MAC + GUEST_MAC + ETHERTYPE + payload
    actual = _recv_exact(sock, deadline, length, what)
    if actual != expected:
        raise ValueError(
            f"{what} mismatch\n  expected {expected.hex()}\n  received {actual.hex()}"
        )


def exchange(parent_socket, deadline_monotonic) -> None:
    """Verify request, reply and ack; return with the socket still open.

    The deadline is absolute time.monotonic() seconds. Raises TimeoutError,
    ValueError for a bad frame, or OSError for a disconnect.
    """
    _expect_frame(
        parent_socket, deadline_monotonic, "request", bytes(range(PAYLOAD_LEN))
    )

    # Excluding 0 and 255 keeps the reply and the ack distinct from the request.
    nonce = secrets.randbelow(254) + 1
    reply = bytes(nonce ^ i for i in range(PAYLOAD_LEN))
    frame = GUEST_MAC + PEER_MAC + ETHERTYPE + reply
    _arm_timeout(parent_socket, deadline_monotonic)
    parent_socket.sendall(struct.pack("!I", len(frame)) + frame)

    _expect_frame(
        parent_socket, deadline_monotonic, "ack", bytes(b ^ 0xFF for b in reply)
    )
