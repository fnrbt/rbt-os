#!/usr/bin/env python3
"""Standard IFF .beam bytecode assembler & W1 test fixture generator for rbt-os.

Emits genuine Erlang/OTP FOR1/BEAM IFF containers with 4-byte-padded chunks:
  AtU8, Code (instruction set 0), StrT, ImpT, ExpT, optional uncompressed LitT.
Uses standard OTP compact-term operand encoding (tags u, i, a, x, y, f, z) and
standard OTP genop.tab opcode numbers.
"""

from __future__ import annotations

import argparse
import os
import struct
import sys
from typing import List, Tuple, Union

# Standard OTP compact-term operand tags
TAG_U = 0
TAG_I = 1
TAG_A = 2
TAG_X = 3
TAG_Y = 4
TAG_F = 5
TAG_H = 6
TAG_Z = 7

Z_LIST = 1
Z_LITERAL = 4

# Standard OTP genop.tab opcodes
OP_LABEL = 1
OP_FUNC_INFO = 2
OP_INT_CODE_END = 3
OP_CALL = 4
OP_CALL_LAST = 5
OP_CALL_ONLY = 6
OP_CALL_EXT = 7
OP_CALL_EXT_LAST = 8
OP_BIF0 = 9
OP_BIF1 = 10
OP_BIF2 = 11
OP_ALLOCATE = 12
OP_ALLOCATE_HEAP = 13
OP_TEST_HEAP = 16
OP_DEALLOCATE = 18
OP_RETURN = 19
OP_SEND = 20
OP_REMOVE_MESSAGE = 21
OP_TIMEOUT = 22
OP_LOOP_REC = 23
OP_LOOP_REC_END = 24
OP_WAIT = 25
OP_WAIT_TIMEOUT = 26
OP_IS_LT = 39
OP_IS_GE = 40
OP_IS_EQ = 41
OP_IS_NE = 42
OP_IS_EQ_EXACT = 43
OP_IS_NE_EXACT = 44
OP_IS_INTEGER = 45
OP_IS_ATOM = 48
OP_IS_PID = 49
OP_IS_REFERENCE = 50
OP_IS_NIL = 52
OP_IS_BINARY = 54
OP_IS_LIST = 55
OP_IS_NONEMPTY_LIST = 56
OP_IS_TUPLE = 57
OP_TEST_ARITY = 58
OP_SELECT_VAL = 59
OP_SELECT_TUPLE_ARITY = 60
OP_JUMP = 61
OP_MOVE = 64
OP_GET_LIST = 65
OP_GET_TUPLE_ELEMENT = 66
OP_PUT_LIST = 69
OP_CALL_EXT_ONLY = 78
OP_BADMATCH = 103
OP_IF_END = 104
OP_CASE_END = 105
OP_GC_BIF1 = 124
OP_GC_BIF2 = 125
OP_GC_BIF3 = 152
OP_PUT_TUPLE2 = 164


def enc_unsigned(tag: int, val: int) -> bytes:
    """Encode non-negative integer using BEAM compact-term encoding."""
    if val < 0:
        raise ValueError(f"Expected non-negative value for tag {tag}, got {val}")
    if val < 16:
        return bytes([(val << 4) | tag])
    if val < 2048:
        hi = (val >> 8) & 0x07
        lo = val & 0xFF
        return bytes([(hi << 5) | 0x08 | tag, lo])
    nbytes = max(2, (val.bit_length() + 7) // 8)
    raw = val.to_bytes(nbytes, "big")
    if nbytes <= 8:
        return bytes([((nbytes - 2) << 5) | 0x18 | tag]) + raw
    return bytes([(7 << 5) | 0x18 | tag]) + enc_unsigned(TAG_U, nbytes - 9) + raw


def enc_signed(val: int) -> bytes:
    """Encode signed integer using BEAM compact-term encoding (tag i)."""
    if 0 <= val < 16:
        return bytes([(val << 4) | TAG_I])
    if 0 <= val < 2048:
        hi = (val >> 8) & 0x07
        lo = val & 0xFF
        return bytes([(hi << 5) | 0x08 | TAG_I, lo])
    # Minimum two's complement byte length (>= 2)
    nbytes = 2
    while True:
        lo_lim = -(1 << (nbytes * 8 - 1))
        hi_lim = (1 << (nbytes * 8 - 1)) - 1
        if lo_lim <= val <= hi_lim:
            break
        nbytes += 1
    raw = val.to_bytes(nbytes, "big", signed=True)
    if nbytes <= 8:
        return bytes([((nbytes - 2) << 5) | 0x18 | TAG_I]) + raw
    return bytes([(7 << 5) | 0x18 | TAG_I]) + enc_unsigned(TAG_U, nbytes - 9) + raw


# Lightweight operand wrappers
class Op:
    def __init__(self, encoded: bytes):
        self.encoded = encoded


def U(v: int) -> Op:
    return Op(enc_unsigned(TAG_U, v))


def I(v: int) -> Op:
    return Op(enc_signed(v))


def X(n: int) -> Op:
    return Op(enc_unsigned(TAG_X, n))


def Y(n: int) -> Op:
    return Op(enc_unsigned(TAG_Y, n))


def F(lbl: int) -> Op:
    return Op(enc_unsigned(TAG_F, lbl))


def NIL() -> Op:
    return Op(enc_unsigned(TAG_A, 0))


def LIT(idx: int) -> Op:
    return Op(bytes([(Z_LITERAL << 4) | TAG_Z]) + enc_unsigned(TAG_U, idx))


class AtomRef:
    """Marks a string as an Erlang atom inside an ETF literal."""
    def __init__(self, name: str):
        self.name = name


def etf_encode_term(val: object) -> bytes:
    """Encode a Python value into standard OTP External Term Format (without 131 header)."""
    if isinstance(val, AtomRef):
        raw = val.name.encode("utf-8")
        if len(raw) > 255:
            raise ValueError(f"Atom too long: {val.name}")
        return bytes([119, len(raw)]) + raw
    if isinstance(val, bool):
        s = b"true" if val else b"false"
        return bytes([119, len(s)]) + s
    if isinstance(val, int):
        if 0 <= val <= 255:
            return bytes([97, val])
        if -(1 << 31) <= val <= (1 << 31) - 1:
            return bytes([98]) + struct.pack(">i", val)
        sign = 1 if val < 0 else 0
        mag = abs(val)
        nbytes = (mag.bit_length() + 7) // 8
        return bytes([110, nbytes, sign]) + mag.to_bytes(nbytes, "little")
    if isinstance(val, bytes):
        return bytes([109]) + struct.pack(">I", len(val)) + val
    if isinstance(val, tuple):
        if len(val) <= 255:
            out = bytearray([104, len(val)])
        else:
            out = bytearray([105]) + struct.pack(">I", len(val))
        for elem in val:
            out.extend(etf_encode_term(elem))
        return bytes(out)
    if isinstance(val, list):
        if not val:
            return bytes([106])
        out = bytearray([108]) + struct.pack(">I", len(val))
        for elem in val:
            out.extend(etf_encode_term(elem))
        out.append(106)
        return bytes(out)
    raise TypeError(f"Unsupported ETF literal type: {type(val)!r}")


def etf_encode(val: object) -> bytes:
    return b"\x83" + etf_encode_term(val)


class BeamBuilder:
    """Builds a real standard FOR1/BEAM IFF file."""

    def __init__(self, module_name: str):
        self.module_name = module_name
        self.atoms: List[str] = []
        self.atom_map: dict[str, int] = {}
        self.imports: List[Tuple[int, int, int]] = []
        self.import_map: dict[Tuple[str, str, int], int] = {}
        self.exports: List[Tuple[int, int, int]] = []
        self.literals: List[bytes] = []
        self.code = bytearray()
        self.max_opcode = 0
        self.max_label = 0
        self.func_count = 0
        self.strt = b""
        # Module name is always atom 1 in BEAM.
        self.atom(module_name)

    def lit(self, val: object) -> Op:
        raw = etf_encode(val)
        for i, existing in enumerate(self.literals):
            if existing == raw:
                return LIT(i)
        idx = len(self.literals)
        self.literals.append(raw)
        return LIT(idx)

    def atom(self, name: str) -> int:
        if name in self.atom_map:
            return self.atom_map[name]
        idx = len(self.atoms) + 1
        self.atoms.append(name)
        self.atom_map[name] = idx
        return idx

    def A(self, name: str) -> Op:
        return Op(enc_unsigned(TAG_A, self.atom(name)))

    def imp(self, mod: str, fun: str, arity: int) -> Op:
        key = (mod, fun, arity)
        if key not in self.import_map:
            idx = len(self.imports)
            self.import_map[key] = idx
            self.imports.append((self.atom(mod), self.atom(fun), arity))
        return U(self.import_map[key])

    def export(self, fun: str, arity: int, lbl: int) -> None:
        self.exports.append((self.atom(fun), arity, lbl))

    def emit(self, opcode: int, *args: Union[Op, List[Op]]) -> None:
        self.max_opcode = max(self.max_opcode, opcode)
        self.code.append(opcode)
        for a in args:
            if isinstance(a, list):
                # Extended list tag (z=1) + length + elements (used by put_tuple2)
                self.code.append((Z_LIST << 4) | TAG_Z)
                self.code.extend(enc_unsigned(TAG_U, len(a)))
                for elem in a:
                    self.code.extend(elem.encoded)
            else:
                self.code.extend(a.encoded)

    def label(self, n: int) -> None:
        if n > self.max_label:
            self.max_label = n
        self.emit(OP_LABEL, U(n))

    def func_info(self, fun: str, arity: int) -> None:
        self.func_count += 1
        self.emit(OP_FUNC_INFO, self.A(self.module_name), self.A(fun), U(arity))

    def int_code_end(self) -> None:
        self.emit(OP_INT_CODE_END)

    def call(self, arity: int, lbl: int) -> None:
        self.emit(OP_CALL, U(arity), F(lbl))

    def call_last(self, arity: int, lbl: int, dealloc: int) -> None:
        self.emit(OP_CALL_LAST, U(arity), F(lbl), U(dealloc))

    def call_only(self, arity: int, lbl: int) -> None:
        self.emit(OP_CALL_ONLY, U(arity), F(lbl))

    def call_ext(self, arity: int, mod: str, fun: str) -> None:
        self.emit(OP_CALL_EXT, U(arity), self.imp(mod, fun, arity))

    def call_ext_last(self, arity: int, mod: str, fun: str, dealloc: int) -> None:
        self.emit(OP_CALL_EXT_LAST, U(arity), self.imp(mod, fun, arity), U(dealloc))

    def call_ext_only(self, arity: int, mod: str, fun: str) -> None:
        self.emit(OP_CALL_EXT_ONLY, U(arity), self.imp(mod, fun, arity))

    def bif0(self, mod: str, fun: str, dst: Op) -> None:
        self.emit(OP_BIF0, self.imp(mod, fun, 0), dst)

    def bif1(self, fail: int, mod: str, fun: str, a1: Op, dst: Op) -> None:
        self.emit(OP_BIF1, F(fail), self.imp(mod, fun, 1), a1, dst)

    def bif2(self, fail: int, mod: str, fun: str, a1: Op, a2: Op, dst: Op) -> None:
        self.emit(OP_BIF2, F(fail), self.imp(mod, fun, 2), a1, a2, dst)

    def gc_bif2(self, fail: int, live: int, mod: str, fun: str, a1: Op, a2: Op, dst: Op) -> None:
        self.emit(OP_GC_BIF2, F(fail), U(live), self.imp(mod, fun, 2), a1, a2, dst)

    def allocate(self, need: int, live: int) -> None:
        self.emit(OP_ALLOCATE, U(need), U(live))

    def allocate_heap(self, need: int, heap_need: int, live: int) -> None:
        self.emit(OP_ALLOCATE_HEAP, U(need), U(heap_need), U(live))

    def test_heap(self, need: int, live: int) -> None:
        self.emit(OP_TEST_HEAP, U(need), U(live))

    def deallocate(self, n: int) -> None:
        self.emit(OP_DEALLOCATE, U(n))

    def ret(self) -> None:
        self.emit(OP_RETURN)

    def send(self) -> None:
        self.emit(OP_SEND)

    def remove_message(self) -> None:
        self.emit(OP_REMOVE_MESSAGE)

    def loop_rec(self, fail: int, dst: Op) -> None:
        self.emit(OP_LOOP_REC, F(fail), dst)

    def loop_rec_end(self, lbl: int) -> None:
        self.emit(OP_LOOP_REC_END, F(lbl))

    def wait(self, lbl: int) -> None:
        self.emit(OP_WAIT, F(lbl))

    def is_eq_exact(self, fail: int, a: Op, b: Op) -> None:
        self.emit(OP_IS_EQ_EXACT, F(fail), a, b)

    def is_ne_exact(self, fail: int, a: Op, b: Op) -> None:
        self.emit(OP_IS_NE_EXACT, F(fail), a, b)

    def is_integer(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_INTEGER, F(fail), a)

    def is_atom(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_ATOM, F(fail), a)

    def is_binary(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_BINARY, F(fail), a)

    def is_nil(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_NIL, F(fail), a)

    def is_tuple(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_TUPLE, F(fail), a)

    def test_arity(self, fail: int, a: Op, arity: int) -> None:
        self.emit(OP_TEST_ARITY, F(fail), a, U(arity))

    def select_val(self, src: Op, fail: int, pairs: List[Tuple[Op, int]]) -> None:
        flat: List[Op] = []
        for val, lbl in pairs:
            flat.append(val)
            flat.append(F(lbl))
        self.emit(OP_SELECT_VAL, src, F(fail), flat)

    def select_tuple_arity(self, src: Op, fail: int, pairs: List[Tuple[int, int]]) -> None:
        flat: List[Op] = []
        for arity, lbl in pairs:
            flat.append(U(arity))
            flat.append(F(lbl))
        self.emit(OP_SELECT_TUPLE_ARITY, src, F(fail), flat)

    def jump(self, lbl: int) -> None:
        self.emit(OP_JUMP, F(lbl))

    def move(self, src: Op, dst: Op) -> None:
        self.emit(OP_MOVE, src, dst)

    def get_tuple_element(self, src: Op, idx: int, dst: Op) -> None:
        self.emit(OP_GET_TUPLE_ELEMENT, src, U(idx), dst)

    def put_tuple2(self, dst: Op, elems: List[Op]) -> None:
        self.emit(OP_PUT_TUPLE2, dst, elems)

    def put_list(self, hd: Op, tl: Op, dst: Op) -> None:
        self.emit(OP_PUT_LIST, hd, tl, dst)

    def get_list(self, src: Op, hd: Op, tl: Op) -> None:
        self.emit(OP_GET_LIST, src, hd, tl)

    def badmatch(self, val: Op) -> None:
        self.emit(OP_BADMATCH, val)

    @staticmethod
    def _chunk(cid: bytes, payload: bytes) -> bytes:
        pad = (4 - (len(payload) & 3)) & 3
        return cid + struct.pack(">I", len(payload)) + payload + (b"\x00" * pad)

    def build(self) -> bytes:
        # AtU8 chunk
        atu8 = bytearray(struct.pack(">I", len(self.atoms)))
        for name in self.atoms:
            raw = name.encode("utf-8")
            if len(raw) > 255:
                raise ValueError(f"Atom too long: {name}")
            atu8.append(len(raw))
            atu8.extend(raw)

        # Code chunk
        code_hdr = struct.pack(">IIIII", 16, 0, self.max_opcode, self.max_label, self.func_count)
        code_payload = code_hdr + bytes(self.code)

        # ImpT chunk
        impt = bytearray(struct.pack(">I", len(self.imports)))
        for m, f, a in self.imports:
            impt.extend(struct.pack(">III", m, f, a))

        # ExpT chunk
        expt = bytearray(struct.pack(">I", len(self.exports)))
        for f, a, lbl in self.exports:
            expt.extend(struct.pack(">III", f, a, lbl))

        body = bytearray(b"BEAM")
        body.extend(self._chunk(b"AtU8", bytes(atu8)))
        body.extend(self._chunk(b"Code", code_payload))
        body.extend(self._chunk(b"StrT", self.strt))
        body.extend(self._chunk(b"ImpT", bytes(impt)))
        body.extend(self._chunk(b"ExpT", bytes(expt)))
        if self.literals:
            litt = bytearray(struct.pack(">II", 0, len(self.literals)))
            for raw in self.literals:
                litt.extend(struct.pack(">I", len(raw)))
                litt.extend(raw)
            body.extend(self._chunk(b"LitT", bytes(litt)))

        return b"FOR1" + struct.pack(">I", len(body)) + bytes(body)


def build_ping_pong() -> bytes:
    """Multi-actor ping-pong fixture. Returns {ok, 13}."""
    b = BeamBuilder("ping_pong")
    b.export("main", 0, 2)
    b.export("pong", 1, 12)

    # main/0: spawn(ping_pong, pong, [0]), ping 1 -> 2, ping 10 -> 11, stop -> {done, 2}, return {ok, 13}
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(3, 0)
    b.bif0("erlang", "self", Y(0))             # Y0 = Self
    b.put_list(I(0), NIL(), X(2))              # X2 = [0]
    b.move(b.A("ping_pong"), X(0))
    b.move(b.A("pong"), X(1))
    b.call_ext(3, "erlang", "spawn")           # X0 = WorkerPid
    b.move(X(0), Y(1))                         # Y1 = WorkerPid

    # Send {ping, Self, 1}
    b.put_tuple2(X(1), [b.A("ping"), Y(0), I(1)])
    b.move(Y(1), X(0))
    b.send()

    # Wait for {pong, V1}
    b.label(3)
    b.loop_rec(5, X(0))
    b.is_tuple(4, X(0))
    b.test_arity(4, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(4, X(1), b.A("pong"))
    b.get_tuple_element(X(0), 1, Y(2))         # Y2 = 2
    b.remove_message()
    b.jump(6)
    b.label(4)
    b.loop_rec_end(3)
    b.label(5)
    b.wait(3)

    # Send {ping, Self, 10}
    b.label(6)
    b.put_tuple2(X(1), [b.A("ping"), Y(0), I(10)])
    b.move(Y(1), X(0))
    b.send()

    # Wait for {pong, V2}
    b.label(7)
    b.loop_rec(9, X(0))
    b.is_tuple(8, X(0))
    b.test_arity(8, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(8, X(1), b.A("pong"))
    b.get_tuple_element(X(0), 1, X(2))         # X2 = 11
    b.remove_message()
    b.gc_bif2(0, 3, "erlang", "+", Y(2), X(2), Y(2))  # Y2 = 2 + 11 = 13
    b.jump(10)
    b.label(8)
    b.loop_rec_end(7)
    b.label(9)
    b.wait(7)

    # Send {stop, Self} and wait for {done, 2}
    b.label(10)
    b.put_tuple2(X(1), [b.A("stop"), Y(0)])
    b.move(Y(1), X(0))
    b.send()

    b.label(15)
    b.loop_rec(17, X(0))
    b.is_tuple(16, X(0))
    b.test_arity(16, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(16, X(1), b.A("done"))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(16, X(2), I(2))
    b.remove_message()
    b.put_tuple2(X(0), [b.A("ok"), Y(2)])      # {ok, 13}
    b.deallocate(3)
    b.ret()
    b.label(16)
    b.loop_rec_end(15)
    b.label(17)
    b.wait(15)

    # pong/1: loop receiving {ping, From, N} -> reply {pong, N+1}, or {stop, From} -> reply {done, Count}
    b.label(11)
    b.func_info("pong", 1)
    b.label(12)
    b.allocate(1, 1)
    b.move(X(0), Y(0))                         # Y0 = Count
    b.label(13)
    b.loop_rec(19, X(0))
    b.is_tuple(18, X(0))
    b.test_arity(14, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(18, X(1), b.A("ping"))
    b.get_tuple_element(X(0), 1, X(2))         # From
    b.get_tuple_element(X(0), 2, X(3))         # N
    b.remove_message()
    b.gc_bif2(0, 4, "erlang", "+", X(3), I(1), X(4))
    b.put_tuple2(X(1), [b.A("pong"), X(4)])
    b.move(X(2), X(0))
    b.send()
    b.gc_bif2(0, 1, "erlang", "+", Y(0), I(1), X(0))
    b.call_last(1, 12, 1)
    b.label(14)
    b.test_arity(18, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(18, X(1), b.A("stop"))
    b.get_tuple_element(X(0), 1, X(2))         # From
    b.remove_message()
    b.put_tuple2(X(1), [b.A("done"), Y(0)])
    b.move(X(2), X(0))
    b.send()
    b.move(b.A("ok"), X(0))
    b.deallocate(1)
    b.ret()
    b.label(18)
    b.loop_rec_end(13)
    b.label(19)
    b.wait(13)

    b.int_code_end()
    return b.build()


def build_selective_recv() -> bytes:
    """Selective receive fixture (out-of-order mailbox preservation + cross-proc wait)."""
    b = BeamBuilder("selective_recv")
    b.export("main", 0, 2)
    b.export("cross_proc", 0, 10)
    b.export("sender", 1, 18)

    # recv_tag/1: selectively receives {Tag, Val} leaving non-matching messages in mailbox.
    b.label(20)
    b.func_info("recv_tag", 1)
    b.label(21)
    b.allocate(1, 1)
    b.move(X(0), Y(0))                         # Y0 = desired Tag
    b.label(22)
    b.loop_rec(24, X(0))
    b.is_tuple(23, X(0))
    b.test_arity(23, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(23, X(1), Y(0))
    b.get_tuple_element(X(0), 1, X(0))         # Val
    b.remove_message()
    b.deallocate(1)
    b.ret()
    b.label(23)
    b.loop_rec_end(22)
    b.label(24)
    b.wait(22)

    # main/0: enqueue {b,20}, {c,30}, {a,10} -> recv a (10), recv b (20), recv c (30) -> {ok, 1230}
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(3, 0)
    b.bif0("erlang", "self", Y(0))

    b.put_tuple2(X(1), [b.A("b"), I(20)])
    b.move(Y(0), X(0))
    b.send()
    b.put_tuple2(X(1), [b.A("c"), I(30)])
    b.move(Y(0), X(0))
    b.send()
    b.put_tuple2(X(1), [b.A("a"), I(10)])
    b.move(Y(0), X(0))
    b.send()

    b.move(b.A("a"), X(0))
    b.call(1, 21)
    b.move(X(0), Y(1))                         # Y1 = 10

    b.move(b.A("b"), X(0))
    b.call(1, 21)
    b.move(X(0), Y(2))                         # Y2 = 20

    b.move(b.A("c"), X(0))
    b.call(1, 21)                              # X0 = 30

    b.gc_bif2(0, 3, "erlang", "*", Y(1), I(100), X(1))
    b.gc_bif2(0, 3, "erlang", "*", Y(2), I(10), X(2))
    b.gc_bif2(0, 3, "erlang", "+", X(1), X(2), X(1))
    b.gc_bif2(0, 2, "erlang", "+", X(1), X(0), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])      # {ok, 1230}
    b.deallocate(3)
    b.ret()

    # cross_proc/0: spawns sender which sends {later, 7} then {urgent, 99}; receives urgent first -> {ok, 9907}
    b.label(9)
    b.func_info("cross_proc", 0)
    b.label(10)
    b.allocate(2, 0)
    b.bif0("erlang", "self", Y(0))
    b.put_list(Y(0), NIL(), X(2))
    b.move(b.A("selective_recv"), X(0))
    b.move(b.A("sender"), X(1))
    b.call_ext(3, "erlang", "spawn")

    b.move(b.A("urgent"), X(0))
    b.call(1, 21)
    b.move(X(0), Y(1))                         # Y1 = 99

    b.move(b.A("later"), X(0))
    b.call(1, 21)                              # X0 = 7

    b.gc_bif2(0, 2, "erlang", "*", Y(1), I(100), X(1))
    b.gc_bif2(0, 2, "erlang", "+", X(1), X(0), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])      # {ok, 9907}
    b.deallocate(2)
    b.ret()

    # sender/1
    b.label(17)
    b.func_info("sender", 1)
    b.label(18)
    b.allocate(1, 1)
    b.move(X(0), Y(0))
    b.put_tuple2(X(1), [b.A("later"), I(7)])
    b.move(Y(0), X(0))
    b.send()
    b.put_tuple2(X(1), [b.A("urgent"), I(99)])
    b.move(Y(0), X(0))
    b.send()
    b.move(b.A("ok"), X(0))
    b.deallocate(1)
    b.ret()

    b.int_code_end()
    return b.build()


def build_supervision() -> bytes:
    """Link & monitor supervision crash recovery fixture."""
    b = BeamBuilder("supervision")
    b.export("main", 0, 2)
    b.export("worker", 1, 30)
    b.export("link_crash", 0, 40)
    b.export("crasher", 0, 50)

    # main/0:
    #   trap_exit = true
    #   W1 = spawn_link(supervision, worker, [1]), Ref1 = monitor(process, W1)
    #   send {crash, Self} to W1
    #   recv {'EXIT', W1, boom}
    #   recv {'DOWN', Ref1, process, W1, boom}
    #   W2 = spawn_link(supervision, worker, [2]), Ref2 = monitor(process, W2)
    #   send {work, Self, 42} to W2
    #   recv {worked, 2, 84}
    #   recv {'EXIT', W2, normal}
    #   recv {'DOWN', Ref2, process, W2, normal}
    #   return {ok, 84}
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(4, 0)
    b.bif0("erlang", "self", Y(0))             # Y0 = Self
    b.move(b.A("trap_exit"), X(0))
    b.move(b.A("true"), X(1))
    b.call_ext(2, "erlang", "process_flag")

    # Spawn & link + monitor worker v1
    b.put_list(I(1), NIL(), X(2))
    b.move(b.A("supervision"), X(0))
    b.move(b.A("worker"), X(1))
    b.call_ext(3, "erlang", "spawn_link")
    b.move(X(0), Y(1))                         # Y1 = W1
    b.move(b.A("process"), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(2))                         # Y2 = Ref1

    # Tell W1 to crash
    b.put_tuple2(X(1), [b.A("crash"), Y(0)])
    b.move(Y(1), X(0))
    b.send()

    # Receive {'EXIT', W1, boom}
    b.label(3)
    b.loop_rec(5, X(0))
    b.is_tuple(4, X(0))
    b.test_arity(4, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(4, X(1), b.A("EXIT"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(4, X(1), Y(1))
    b.get_tuple_element(X(0), 2, X(1))
    b.is_eq_exact(4, X(1), b.A("boom"))
    b.remove_message()
    b.jump(6)
    b.label(4)
    b.loop_rec_end(3)
    b.label(5)
    b.wait(3)

    # Receive {'DOWN', Ref1, process, W1, boom}
    b.label(6)
    b.loop_rec(8, X(0))
    b.is_tuple(7, X(0))
    b.test_arity(7, X(0), 5)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(7, X(1), b.A("DOWN"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(7, X(1), Y(2))
    b.get_tuple_element(X(0), 2, X(1))
    b.is_eq_exact(7, X(1), b.A("process"))
    b.get_tuple_element(X(0), 3, X(1))
    b.is_eq_exact(7, X(1), Y(1))
    b.get_tuple_element(X(0), 4, X(1))
    b.is_eq_exact(7, X(1), b.A("boom"))
    b.remove_message()
    b.jump(9)
    b.label(7)
    b.loop_rec_end(6)
    b.label(8)
    b.wait(6)

    # Respawn worker v2 (generation 2)
    b.label(9)
    b.put_list(I(2), NIL(), X(2))
    b.move(b.A("supervision"), X(0))
    b.move(b.A("worker"), X(1))
    b.call_ext(3, "erlang", "spawn_link")
    b.move(X(0), Y(1))                         # Y1 = W2
    b.move(b.A("process"), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(2))                         # Y2 = Ref2

    b.put_tuple2(X(1), [b.A("work"), Y(0), I(42)])
    b.move(Y(1), X(0))
    b.send()

    # Receive {worked, 2, Res}
    b.label(10)
    b.loop_rec(12, X(0))
    b.is_tuple(11, X(0))
    b.test_arity(11, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(11, X(1), b.A("worked"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(11, X(1), I(2))
    b.get_tuple_element(X(0), 2, Y(3))         # Y3 = 84
    b.remove_message()
    b.jump(13)
    b.label(11)
    b.loop_rec_end(10)
    b.label(12)
    b.wait(10)

    # Receive {'EXIT', W2, normal}
    b.label(13)
    b.loop_rec(15, X(0))
    b.is_tuple(14, X(0))
    b.test_arity(14, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(14, X(1), b.A("EXIT"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(14, X(1), Y(1))
    b.get_tuple_element(X(0), 2, X(1))
    b.is_eq_exact(14, X(1), b.A("normal"))
    b.remove_message()
    b.jump(16)
    b.label(14)
    b.loop_rec_end(13)
    b.label(15)
    b.wait(13)

    # Receive {'DOWN', Ref2, process, W2, normal}
    b.label(16)
    b.loop_rec(18, X(0))
    b.is_tuple(17, X(0))
    b.test_arity(17, X(0), 5)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(17, X(1), b.A("DOWN"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(17, X(1), Y(2))
    b.get_tuple_element(X(0), 2, X(1))
    b.is_eq_exact(17, X(1), b.A("process"))
    b.get_tuple_element(X(0), 3, X(1))
    b.is_eq_exact(17, X(1), Y(1))
    b.get_tuple_element(X(0), 4, X(1))
    b.is_eq_exact(17, X(1), b.A("normal"))
    b.remove_message()
    b.put_tuple2(X(0), [b.A("ok"), Y(3)])      # {ok, 84}
    b.deallocate(4)
    b.ret()
    b.label(17)
    b.loop_rec_end(16)
    b.label(18)
    b.wait(16)

    # worker/1: handles {crash, _} -> exit(boom), or {work, From, N} -> reply {worked, Gen, N*2}
    b.label(29)
    b.func_info("worker", 1)
    b.label(30)
    b.allocate(1, 1)
    b.move(X(0), Y(0))                         # Y0 = Gen
    b.label(31)
    b.loop_rec(34, X(0))
    b.is_tuple(33, X(0))
    b.test_arity(32, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(33, X(1), b.A("crash"))
    b.remove_message()
    b.move(b.A("boom"), X(0))
    b.call_ext_last(1, "erlang", "exit", 1)
    b.label(32)
    b.test_arity(33, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(33, X(1), b.A("work"))
    b.get_tuple_element(X(0), 1, X(2))         # From
    b.get_tuple_element(X(0), 2, X(3))         # N
    b.remove_message()
    b.gc_bif2(0, 4, "erlang", "*", X(3), I(2), X(4))
    b.put_tuple2(X(1), [b.A("worked"), Y(0), X(4)])
    b.move(X(2), X(0))
    b.send()
    b.move(b.A("ok"), X(0))
    b.deallocate(1)
    b.ret()
    b.label(33)
    b.loop_rec_end(31)
    b.label(34)
    b.wait(31)

    # link_crash/0: trap_exit=false, spawns linked crasher -> parent dies with `boom`
    b.label(39)
    b.func_info("link_crash", 0)
    b.label(40)
    b.allocate(0, 0)
    b.move(b.A("supervision"), X(0))
    b.move(b.A("crasher"), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "erlang", "spawn_link")
    b.label(41)
    b.loop_rec(43, X(0))
    b.label(42)
    b.loop_rec_end(41)
    b.label(43)
    b.wait(41)

    # crasher/0: immediately exits with `boom`
    b.label(49)
    b.func_info("crasher", 0)
    b.label(50)
    b.move(b.A("boom"), X(0))
    b.call_ext_only(1, "erlang", "exit")

    b.int_code_end()
    return b.build()


def build_caps() -> bytes:
    """Capability grant & strict ambient-BIF denial fixture."""
    b = BeamBuilder("caps")
    b.export("main", 0, 2)
    b.export("try_os_cmd", 0, 30)
    b.export("try_file_open", 0, 32)
    b.export("try_tcp_connect", 0, 34)

    # Helper wait_down_denied/1 (Y0=Ref, Y1=Pid passed via X0=Pid, X1=Ref)
    b.label(20)
    b.func_info("wait_down_denied", 2)
    b.label(21)
    b.allocate(2, 2)
    b.move(X(0), Y(0))                         # Pid
    b.move(X(1), Y(1))                         # Ref
    b.label(22)
    b.loop_rec(24, X(0))
    b.is_tuple(23, X(0))
    b.test_arity(23, X(0), 5)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(23, X(1), b.A("DOWN"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(23, X(1), Y(1))
    b.get_tuple_element(X(0), 2, X(1))
    b.is_eq_exact(23, X(1), b.A("process"))
    b.get_tuple_element(X(0), 3, X(1))
    b.is_eq_exact(23, X(1), Y(0))
    b.get_tuple_element(X(0), 4, X(1))
    b.is_eq_exact(23, X(1), b.A("cap_denied"))
    b.remove_message()
    b.move(b.A("ok"), X(0))
    b.deallocate(2)
    b.ret()
    b.label(23)
    b.loop_rec_end(22)
    b.label(24)
    b.wait(22)

    # main/0
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(2, 0)

    # 1. rbt_cap:clock_ns() -> must be integer
    b.call_ext(0, "rbt_cap", "clock_ns")
    b.is_integer(9, X(0))

    # 2. rbt_cap:random(8) -> must be 8-byte binary
    b.move(I(8), X(0))
    b.call_ext(1, "rbt_cap", "random")
    b.is_binary(9, X(0))
    b.bif1(9, "erlang", "byte_size", X(0), X(1))
    b.is_eq_exact(9, X(1), I(8))

    # 3. rbt_cap:pkg_open(HashHi, HashLo) -> must return {ok, Handle, Size}
    b.move(I(0x0123456789ABCDEF), X(0))
    b.move(I(0x0FEDCBA987654321), X(1))
    b.call_ext(2, "rbt_cap", "pkg_open")
    b.is_tuple(9, X(0))
    b.test_arity(9, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(9, X(1), b.A("ok"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_integer(9, X(1))
    b.get_tuple_element(X(0), 2, X(1))
    b.is_integer(9, X(1))

    # 4. Denied ambient BIF: os:cmd/1
    b.move(b.A("caps"), X(0))
    b.move(b.A("try_os_cmd"), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "erlang", "spawn_monitor")
    b.get_tuple_element(X(0), 0, Y(0))
    b.get_tuple_element(X(0), 1, Y(1))
    b.move(Y(0), X(0))
    b.move(Y(1), X(1))
    b.call(2, 21)

    # 5. Denied ambient BIF: file:open/2
    b.move(b.A("caps"), X(0))
    b.move(b.A("try_file_open"), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "erlang", "spawn_monitor")
    b.get_tuple_element(X(0), 0, Y(0))
    b.get_tuple_element(X(0), 1, Y(1))
    b.move(Y(0), X(0))
    b.move(Y(1), X(1))
    b.call(2, 21)

    # 6. Denied ambient BIF: gen_tcp:connect/2
    b.move(b.A("caps"), X(0))
    b.move(b.A("try_tcp_connect"), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "erlang", "spawn_monitor")
    b.get_tuple_element(X(0), 0, Y(0))
    b.get_tuple_element(X(0), 1, Y(1))
    b.move(Y(0), X(0))
    b.move(Y(1), X(1))
    b.call(2, 21)

    b.put_tuple2(X(0), [b.A("ok"), b.A("verified")])
    b.deallocate(2)
    b.ret()

    b.label(9)
    b.badmatch(X(0))

    # try_os_cmd/0
    b.label(29)
    b.func_info("try_os_cmd", 0)
    b.label(30)
    b.move(b.A("id"), X(0))
    b.call_ext_only(1, "os", "cmd")

    # try_file_open/0
    b.label(31)
    b.func_info("try_file_open", 0)
    b.label(32)
    b.move(b.A("secret"), X(0))
    b.move(b.A("read"), X(1))
    b.call_ext_only(2, "file", "open")

    # try_tcp_connect/0
    b.label(33)
    b.func_info("try_tcp_connect", 0)
    b.label(34)
    b.move(b.A("localhost"), X(0))
    b.move(I(80), X(1))
    b.call_ext_only(2, "gen_tcp", "connect")

    b.int_code_end()
    return b.build()


def build_w2_features() -> bytes:
    """Wave 2 feature fixture: LitT (z=4), select_val, select_tuple_arity,
    func_info MFA stack trace, and full 128-bit rbt_cap:pkg_open_bin/1.
    """
    b = BeamBuilder("w2_features")
    b.export("main", 0, 2)
    b.export("dispatch_atom", 1, 20)
    b.export("dispatch_tuple", 1, 30)
    b.export("crash_trace", 0, 40)
    b.export("outer", 1, 50)
    b.export("inner", 1, 60)
    b.export("pkg_bin_ok", 0, 70)
    b.export("pkg_bin_bad_len", 0, 80)

    cfg_lit = b.lit((AtomRef("cfg"), 42, [1, 2]))
    hash16_ok = b.lit(bytes.fromhex("F123456789ABCDEFFEDCBA9876543210"))
    hash15_bad = b.lit(bytes.fromhex("0102030405060708090A0B0C0D0E0F"))
    neg_big_lit = b.lit(-5000000000)

    # main/0: combines LitT literal loads, select_val (atom, int, literal tuple),
    # and select_tuple_arity -> returns {ok, 1200}
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(2, 0)

    # Load literal tuple {cfg, 42, [1, 2]} into X0, check select_val against literal
    b.move(cfg_lit, X(0))
    b.select_val(X(0), 99, [(cfg_lit, 3)])
    b.label(3)
    b.get_tuple_element(X(0), 1, Y(0))         # Y0 = 42

    # Check negative 64-bit-range literal via SMALL_BIG_EXT / INTEGER_EXT
    b.move(neg_big_lit, X(1))
    b.gc_bif2(99, 2, "erlang", "+", X(1), I(5000000008), X(1))  # X1 = 8
    b.gc_bif2(99, 2, "erlang", "+", Y(0), X(1), Y(0))           # Y0 = 50

    # dispatch_atom(alpha -> 10, beta -> 20, gamma -> 30, other -> 0)
    b.move(b.A("beta"), X(0))
    b.call(1, 20)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))           # Y0 = 70

    b.move(b.A("gamma"), X(0))
    b.call(1, 20)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))           # Y0 = 100

    b.move(b.A("other"), X(0))
    b.call(1, 20)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))           # Y0 = 100

    # select_val on integer
    b.move(I(200), X(0))
    b.select_val(X(0), 99, [(I(100), 4), (I(200), 5)])
    b.label(4)
    b.move(I(1), X(0))
    b.jump(6)
    b.label(5)
    b.move(I(1000), X(0))
    b.label(6)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))           # Y0 = 1100

    # select_tuple_arity on 2-tuple (20), 3-tuple (30), 4-tuple (40), non-tuple (10)
    b.put_tuple2(X(0), [b.A("a"), b.A("b")])
    b.call(1, 30)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))           # Y0 = 1120

    b.put_tuple2(X(0), [b.A("a"), b.A("b"), b.A("c")])
    b.call(1, 30)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))           # Y0 = 1150

    b.put_tuple2(X(0), [b.A("a"), b.A("b"), b.A("c"), b.A("d")])
    b.call(1, 30)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))           # Y0 = 1190

    b.move(b.A("not_a_tuple"), X(0))
    b.call(1, 30)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))           # Y0 = 1200

    b.put_tuple2(X(0), [b.A("ok"), Y(0)])
    b.deallocate(2)
    b.ret()

    # dispatch_atom/1
    b.label(19)
    b.func_info("dispatch_atom", 1)
    b.label(20)
    b.select_val(X(0), 24, [(b.A("alpha"), 21), (b.A("beta"), 22), (b.A("gamma"), 23)])
    b.label(21)
    b.move(I(10), X(0))
    b.ret()
    b.label(22)
    b.move(I(20), X(0))
    b.ret()
    b.label(23)
    b.move(I(30), X(0))
    b.ret()
    b.label(24)
    b.move(I(0), X(0))
    b.ret()

    # dispatch_tuple/1
    b.label(29)
    b.func_info("dispatch_tuple", 1)
    b.label(30)
    b.select_tuple_arity(X(0), 34, [(2, 31), (3, 32), (4, 33)])
    b.label(31)
    b.move(I(20), X(0))
    b.ret()
    b.label(32)
    b.move(I(30), X(0))
    b.ret()
    b.label(33)
    b.move(I(40), X(0))
    b.ret()
    b.label(34)
    b.move(I(10), X(0))
    b.ret()

    # crash_trace/0: spawns monitored outer(0) -> inner(0) -> func_info
    # Returns the Reason field from {'DOWN', Ref, process, Pid, Reason}.
    b.label(39)
    b.func_info("crash_trace", 0)
    b.label(40)
    b.allocate(2, 0)
    b.put_list(I(0), NIL(), X(2))
    b.move(b.A("w2_features"), X(0))
    b.move(b.A("outer"), X(1))
    b.call_ext(3, "erlang", "spawn_monitor")
    b.get_tuple_element(X(0), 0, Y(0))         # Pid
    b.get_tuple_element(X(0), 1, Y(1))         # Ref
    b.label(41)
    b.loop_rec(43, X(0))
    b.is_tuple(42, X(0))
    b.test_arity(42, X(0), 5)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(42, X(1), b.A("DOWN"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(42, X(1), Y(1))
    b.get_tuple_element(X(0), 4, X(0))         # Reason = {function_clause, [{w2_features, inner, 1}, {w2_features, outer, 1}]}
    b.remove_message()
    b.deallocate(2)
    b.ret()
    b.label(42)
    b.loop_rec_end(41)
    b.label(43)
    b.wait(41)

    # outer/1: non-tail call to inner/1 so outer/1 stays on CP stack
    b.label(49)
    b.func_info("outer", 1)
    b.label(50)
    b.allocate(0, 1)
    b.call(1, 60)
    b.deallocate(0)
    b.ret()

    # inner/1: matches 99 only; 0 falls straight into func_info (label 59)!
    b.label(59)
    b.func_info("inner", 1)
    b.label(60)
    b.is_eq_exact(59, X(0), I(99))
    b.move(b.A("ok"), X(0))
    b.ret()

    # pkg_bin_ok/0: opens full 128-bit binary hash literal via rbt_cap:pkg_open_bin/1
    b.label(69)
    b.func_info("pkg_bin_ok", 0)
    b.label(70)
    b.allocate(0, 0)
    b.move(hash16_ok, X(0))
    b.call_ext(1, "rbt_cap", "pkg_open_bin")
    b.is_tuple(99, X(0))
    b.test_arity(99, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(99, X(1), b.A("ok"))
    b.get_tuple_element(X(0), 2, X(2))
    b.put_tuple2(X(0), [b.A("ok"), X(2)])
    b.deallocate(0)
    b.ret()

    # pkg_bin_bad_len/0: passes malformed 15-byte binary -> must exit {badarg, [{w2_features, pkg_bin_bad_len, 0}]}
    b.label(79)
    b.func_info("pkg_bin_bad_len", 0)
    b.label(80)
    b.move(hash15_bad, X(0))
    b.call_ext_only(1, "rbt_cap", "pkg_open_bin")

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_gc_stress() -> bytes:
    """Per-process stop-the-copy GC stress fixture.
    Allocates ~4,800+ words of short-lived tuples/lists/binaries inside a 512-word
    (3-page) isolated arena while preserving a live DAG sentinel across all GC cycles.
    """
    b = BeamBuilder("gc_stress")
    b.export("main", 0, 2)
    b.export("loop", 3, 12)
    b.export("cross_proc", 0, 20)
    b.export("holder", 1, 30)

    bin16 = b.lit(bytes(range(16)))  # 3 words per copy -> 300 copies = 900 words alone

    # main/0: Sentinel = {alive, 42, [7, 8]}, calls loop(300, 0, Sentinel)
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(2, 0)
    b.put_list(I(8), NIL(), X(1))
    b.put_list(I(7), X(1), X(1))
    b.put_tuple2(Y(0), [b.A("alive"), I(42), X(1)])
    b.move(Y(0), Y(1))                         # Shared DAG alias to same tuple
    b.move(I(300), X(0))
    b.move(I(0), X(1))
    b.move(Y(0), X(2))
    b.call(3, 12)
    # Verify Sentinel survived GC intact AND DAG sharing was preserved!
    b.is_eq_exact(99, Y(0), Y(1))
    b.get_tuple_element(Y(0), 0, X(1))
    b.is_eq_exact(99, X(1), b.A("alive"))
    b.get_tuple_element(Y(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(42))
    b.get_tuple_element(Y(0), 2, X(1))
    b.get_list(X(1), X(2), X(3))
    b.is_eq_exact(99, X(2), I(7))
    b.get_list(X(3), X(2), X(3))
    b.is_eq_exact(99, X(2), I(8))
    b.is_nil(99, X(3))
    b.put_tuple2(X(0), [b.A("ok"), X(0)])      # {ok, 300}
    b.deallocate(2)
    b.ret()

    # loop(N, Acc, Sentinel)
    b.label(11)
    b.func_info("loop", 3)
    b.label(12)
    b.select_val(X(0), 14, [(I(0), 13)])
    b.label(13)
    # Verify Sentinel still intact at end of loop
    b.is_tuple(99, X(2))
    b.test_arity(99, X(2), 3)
    b.get_tuple_element(X(2), 0, X(3))
    b.is_eq_exact(99, X(3), b.A("alive"))
    b.move(X(1), X(0))
    b.ret()

    b.label(14)
    # Allocate ~16 words of dead garbage per iteration (4-tuple + 4-elem list + 16B binary)
    b.test_heap(16, 3)
    b.put_list(I(4), NIL(), X(3))
    b.put_list(I(3), X(3), X(3))
    b.put_list(I(2), X(3), X(3))
    b.put_list(X(0), X(3), X(3))
    b.move(bin16, X(4))
    b.put_tuple2(X(5), [b.A("trash"), X(0), X(3), X(4)])
    # Overwrite dead X regs before tail call so only X0..X2 stay live
    b.move(NIL(), X(3))
    b.move(NIL(), X(4))
    b.move(NIL(), X(5))
    b.gc_bif2(99, 3, "erlang", "-", X(0), I(1), X(0))
    b.gc_bif2(99, 3, "erlang", "+", X(1), I(1), X(1))
    b.call_only(3, 12)

    # cross_proc/0: ensures sibling actor's live mailbox tuple is unaffected by GC
    b.label(19)
    b.func_info("cross_proc", 0)
    b.label(20)
    b.allocate(2, 0)
    b.bif0("erlang", "self", Y(0))
    b.put_list(Y(0), NIL(), X(2))
    b.move(b.A("gc_stress"), X(0))
    b.move(b.A("holder"), X(1))
    b.call_ext(3, "erlang", "spawn")
    b.move(X(0), Y(1))
    # Send {keep, 555} before running heavy GC loop on self
    b.put_tuple2(X(1), [b.A("keep"), I(555)])
    b.move(Y(1), X(0))
    b.send()
    b.call(0, 2)
    b.get_tuple_element(X(0), 1, Y(0))         # Y0 = 300
    b.put_tuple2(X(1), [b.A("release"), b.A("ok")])
    b.move(Y(1), X(0))
    b.send()
    # Wait for {kept, 555}
    b.label(21)
    b.loop_rec(23, X(0))
    b.is_tuple(22, X(0))
    b.test_arity(22, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(22, X(1), b.A("kept"))
    b.get_tuple_element(X(0), 1, X(1))
    b.remove_message()
    b.gc_bif2(99, 2, "erlang", "+", Y(0), X(1), X(1))  # 300 + 555 = 855
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(2)
    b.ret()
    b.label(22)
    b.loop_rec_end(21)
    b.label(23)
    b.wait(21)

    # holder/1: waits for {release, ok}, then reads {keep, V} and replies {kept, V}
    b.label(29)
    b.func_info("holder", 1)
    b.label(30)
    b.allocate(1, 1)
    b.move(X(0), Y(0))
    b.label(31)
    b.loop_rec(33, X(0))
    b.is_tuple(32, X(0))
    b.test_arity(32, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(32, X(1), b.A("release"))
    b.remove_message()
    b.jump(34)
    b.label(32)
    b.loop_rec_end(31)
    b.label(33)
    b.wait(31)
    b.label(34)
    b.loop_rec(36, X(0))
    b.is_tuple(35, X(0))
    b.test_arity(35, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(35, X(1), b.A("keep"))
    b.get_tuple_element(X(0), 1, X(2))
    b.remove_message()
    b.put_tuple2(X(1), [b.A("kept"), X(2)])
    b.move(Y(0), X(0))
    b.send()
    b.move(b.A("ok"), X(0))
    b.deallocate(1)
    b.ret()
    b.label(35)
    b.loop_rec_end(34)
    b.label(36)
    b.wait(34)

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


FIXTURES = {
    "ping_pong": build_ping_pong,
    "selective_recv": build_selective_recv,
    "supervision": build_supervision,
    "caps": build_caps,
    "w2_features": build_w2_features,
    "gc_stress": build_gc_stress,
}


def emit_c_header(path: str, blobs: dict[str, bytes]) -> None:
    lines = [
        "/* Auto-generated by user/beam/mk_beam.py — do not edit by hand. */",
        "#ifndef RBT_BEAM_FIXTURES_H",
        "#define RBT_BEAM_FIXTURES_H",
        "",
        "#include <stddef.h>",
        "#include <stdint.h>",
        "",
    ]
    for name, data in blobs.items():
        lines.append(f"static const uint8_t g_beam_{name}[] = {{")
        for i in range(0, len(data), 12):
            chunk = ", ".join(f"0x{b:02x}" for b in data[i : i + 12])
            lines.append(f"    {chunk},")
        lines.append("};")
        lines.append(f"static const size_t g_beam_{name}_len = sizeof(g_beam_{name});")
        lines.append("")
    lines.append("#endif /* RBT_BEAM_FIXTURES_H */")
    lines.append("")
    with open(path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines))


def main() -> int:
    ap = argparse.ArgumentParser(description="Assemble standard IFF .beam fixtures for rbt-os.")
    ap.add_argument("--out-dir", help="Directory to write .beam files into")
    ap.add_argument("--emit-header", help="Path to write C header embedding all fixtures")
    args = ap.parse_args()

    blobs = {name: fn() for name, fn in FIXTURES.items()}

    if args.out_dir:
        os.makedirs(args.out_dir, exist_ok=True)
        for name, data in blobs.items():
            out_path = os.path.join(args.out_dir, f"{name}.beam")
            with open(out_path, "wb") as f:
                f.write(data)
            print(f"wrote {out_path} ({len(data)} bytes)")

    if args.emit_header:
        parent = os.path.dirname(os.path.abspath(args.emit_header))
        os.makedirs(parent, exist_ok=True)
        emit_c_header(args.emit_header, blobs)
        print(f"wrote {args.emit_header}")

    if not args.out_dir and not args.emit_header:
        for name, data in blobs.items():
            print(f"{name}.beam: {len(data)} bytes")
    return 0


if __name__ == "__main__":
    sys.exit(main())
