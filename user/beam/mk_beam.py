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
import zlib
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
OP_IS_FUNCTION = 53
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
OP_CALL_FUN = 75
OP_CALL_EXT_ONLY = 78
OP_BADMATCH = 103
OP_IF_END = 104
OP_CASE_END = 105
OP_BS_START_MATCH2 = 116
OP_BS_GET_INTEGER2 = 117
OP_BS_GET_BINARY2 = 119
OP_BS_SKIP_BITS2 = 120
OP_BS_TEST_TAIL2 = 121
OP_GC_BIF1 = 124
OP_GC_BIF2 = 125
OP_TRIM = 136
OP_GC_BIF3 = 152
OP_IS_FUNCTION2 = 153
OP_PUT_MAP_ASSOC = 154
OP_PUT_MAP_EXACT = 155
OP_IS_MAP = 156
OP_GET_MAP_ELEMENTS = 157
OP_HAS_MAP_FIELDS = 158
OP_GET_HD = 162
OP_GET_TL = 163
OP_PUT_TUPLE2 = 164
OP_BS_START_MATCH3 = 166
OP_SWAP = 169
OP_BS_START_MATCH4 = 170
OP_MAKE_FUN3 = 171
OP_INIT_YREGS = 172
OP_CALL_FUN2 = 178
OP_BS_CREATE_BIN = 179
OP_BS_MATCH = 182

# Bit-syntax field flags (OTP erl_bits.h)
BSF_LITTLE = 0x02
BSF_SIGNED = 0x04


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
    if isinstance(val, dict):
        out = bytearray([116]) + struct.pack(">I", len(val))
        for k, v in val.items():
            out.extend(etf_encode_term(k))
            out.extend(etf_encode_term(v))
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
        self.funs: List[Tuple[int, int, int, int, int, int]] = []
        self.literals: List[bytes] = []
        self.code = bytearray()
        self.max_opcode = 0
        self.max_label = 0
        self.func_count = 0
        self.strt = b""
        self.litt_compress: str | None = None  # None | "stored" | "fixed" | "dynamic"
        # Module name is always atom 1 in BEAM.
        self.atom(module_name)

    def fun_entry(self, name: str, arity: int, label: int, num_free: int, old_uniq: int = 0) -> int:
        idx = len(self.funs)
        self.funs.append((self.atom(name), arity, label, idx, num_free, old_uniq))
        return idx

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

    def gc_bif1(self, fail: int, live: int, mod: str, fun: str, a1: Op, dst: Op) -> None:
        self.emit(OP_GC_BIF1, F(fail), U(live), self.imp(mod, fun, 1), a1, dst)

    def gc_bif2(self, fail: int, live: int, mod: str, fun: str, a1: Op, a2: Op, dst: Op) -> None:
        self.emit(OP_GC_BIF2, F(fail), U(live), self.imp(mod, fun, 2), a1, a2, dst)

    def gc_bif3(self, fail: int, live: int, mod: str, fun: str, a1: Op, a2: Op, a3: Op, dst: Op) -> None:
        self.emit(OP_GC_BIF3, F(fail), U(live), self.imp(mod, fun, 3), a1, a2, a3, dst)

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

    def timeout(self) -> None:
        self.emit(OP_TIMEOUT)

    def is_eq_exact(self, fail: int, a: Op, b: Op) -> None:
        self.emit(OP_IS_EQ_EXACT, F(fail), a, b)

    def is_ne_exact(self, fail: int, a: Op, b: Op) -> None:
        self.emit(OP_IS_NE_EXACT, F(fail), a, b)

    def is_lt(self, fail: int, a: Op, b: Op) -> None:
        self.emit(OP_IS_LT, F(fail), a, b)

    def is_ge(self, fail: int, a: Op, b: Op) -> None:
        self.emit(OP_IS_GE, F(fail), a, b)

    def is_integer(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_INTEGER, F(fail), a)

    def is_atom(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_ATOM, F(fail), a)

    def is_reference(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_REFERENCE, F(fail), a)

    def is_binary(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_BINARY, F(fail), a)

    def is_nil(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_NIL, F(fail), a)

    def is_function(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_FUNCTION, F(fail), a)

    def is_function2(self, fail: int, a: Op, arity: Op) -> None:
        self.emit(OP_IS_FUNCTION2, F(fail), a, arity)

    def is_tuple(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_TUPLE, F(fail), a)

    def is_map(self, fail: int, a: Op) -> None:
        self.emit(OP_IS_MAP, F(fail), a)

    def put_map_assoc(self, fail: int, src: Op, dst: Op, live: int, pairs: List[tuple[Op, Op]]) -> None:
        flat: List[Op] = []
        for k, v in pairs:
            flat.append(k)
            flat.append(v)
        self.emit(OP_PUT_MAP_ASSOC, F(fail), src, dst, U(live), flat)

    def put_map_exact(self, fail: int, src: Op, dst: Op, live: int, pairs: List[tuple[Op, Op]]) -> None:
        flat: List[Op] = []
        for k, v in pairs:
            flat.append(k)
            flat.append(v)
        self.emit(OP_PUT_MAP_EXACT, F(fail), src, dst, U(live), flat)

    def get_map_elements(self, fail: int, src: Op, pairs: List[tuple[Op, Op]]) -> None:
        flat: List[Op] = []
        for k, d in pairs:
            flat.append(k)
            flat.append(d)
        self.emit(OP_GET_MAP_ELEMENTS, F(fail), src, flat)

    def has_map_fields(self, fail: int, src: Op, keys: List[Op]) -> None:
        self.emit(OP_HAS_MAP_FIELDS, F(fail), src, list(keys))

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

    def get_hd(self, src: Op, dst: Op) -> None:
        self.emit(OP_GET_HD, src, dst)

    def get_tl(self, src: Op, dst: Op) -> None:
        self.emit(OP_GET_TL, src, dst)

    def trim(self, n: int, remaining: int) -> None:
        self.emit(OP_TRIM, U(n), U(remaining))

    def init_yregs(self, yregs: List[Op]) -> None:
        self.emit(OP_INIT_YREGS, yregs)

    def swap(self, r1: Op, r2: Op) -> None:
        self.emit(OP_SWAP, r1, r2)

    def make_fun3(self, fun_idx: int, dst: Op, env: List[Op]) -> None:
        self.emit(OP_MAKE_FUN3, U(fun_idx), dst, env)

    def call_fun(self, arity: int) -> None:
        self.emit(OP_CALL_FUN, U(arity))

    def call_fun2(self, tag: Op, arity: int, fun_reg: Op) -> None:
        self.emit(OP_CALL_FUN2, tag, U(arity), fun_reg)

    def bs_start_match2(self, fail: int, bin_op: Op, live: int, slots: int, dst: Op) -> None:
        self.emit(OP_BS_START_MATCH2, F(fail), bin_op, U(live), U(slots), dst)

    def bs_start_match3(self, fail: int, bin_op: Op, live: int, dst: Op) -> None:
        self.emit(OP_BS_START_MATCH3, F(fail), bin_op, U(live), dst)

    def bs_start_match4(self, fail: Op, live: int, src: Op, dst: Op) -> None:
        self.emit(OP_BS_START_MATCH4, fail, U(live), src, dst)

    def bs_get_integer2(self, fail: int, ctx: Op, live: int, size: Op, unit: int, flags: int, dst: Op) -> None:
        self.emit(OP_BS_GET_INTEGER2, F(fail), ctx, U(live), size, U(unit), U(flags), dst)

    def bs_get_binary2(self, fail: int, ctx: Op, live: int, size: Op, unit: int, flags: int, dst: Op) -> None:
        self.emit(OP_BS_GET_BINARY2, F(fail), ctx, U(live), size, U(unit), U(flags), dst)

    def bs_skip_bits2(self, fail: int, ctx: Op, size: Op, unit: int, flags: int) -> None:
        self.emit(OP_BS_SKIP_BITS2, F(fail), ctx, size, U(unit), U(flags))

    def bs_test_tail2(self, fail: int, ctx: Op, bits: int) -> None:
        self.emit(OP_BS_TEST_TAIL2, F(fail), ctx, U(bits))

    def bs_match(self, fail: int, ctx: Op, cmds: List[Op]) -> None:
        self.emit(OP_BS_MATCH, F(fail), ctx, cmds)

    def bs_create_bin(self, fail: Op, alloc: int, live: int, unit: int,
                      dst: Op, segs: List[Op]) -> None:
        self.emit(OP_BS_CREATE_BIN, fail, U(alloc), U(live), U(unit), dst, segs)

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
        if self.funs:
            funt = bytearray(struct.pack(">I", len(self.funs)))
            for atom_idx, ar, lbl, idx, nfree, old_uniq in self.funs:
                funt.extend(struct.pack(">IIIIII", atom_idx, ar, lbl, idx, nfree, old_uniq))
            body.extend(self._chunk(b"FunT", bytes(funt)))
        if self.literals:
            lit_table = bytearray(struct.pack(">I", len(self.literals)))
            for raw in self.literals:
                lit_table.extend(struct.pack(">I", len(raw)))
                lit_table.extend(raw)
            if self.litt_compress is None:
                litt = struct.pack(">I", 0) + bytes(lit_table)
            elif self.litt_compress == "stored":
                z = zlib.compress(bytes(lit_table), level=0)
                assert ((z[2] >> 1) & 3) == 0, f"expected stored btype=0, got {(z[2] >> 1) & 3}"
                litt = struct.pack(">I", len(lit_table)) + z
            elif self.litt_compress == "fixed":
                co = zlib.compressobj(level=6, strategy=zlib.Z_FIXED)
                z = co.compress(bytes(lit_table)) + co.flush()
                assert ((z[2] >> 1) & 3) == 1, f"expected fixed btype=1, got {(z[2] >> 1) & 3}"
                litt = struct.pack(">I", len(lit_table)) + z
            elif self.litt_compress == "dynamic":
                z = zlib.compress(bytes(lit_table), level=9)
                assert ((z[2] >> 1) & 3) == 2, f"expected dynamic btype=2, got {(z[2] >> 1) & 3}"
                litt = struct.pack(">I", len(lit_table)) + z
            else:
                raise ValueError(f"Unknown litt_compress mode: {self.litt_compress!r}")
            body.extend(self._chunk(b"LitT", litt))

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


# Real kernel-provisioned Packages/1 "pal-test" assets (os/pal_probe.fs).
PAL_TEST_HELLO_BYTES = b"from-packages-1"
PAL_TEST_HELLO_SHA256_PREFIX = bytes.fromhex("F694CE8DD5ED305769B458AD8C5C2657")
PAL_TEST_CONFIG_BYTES = b"rbt-pal-w2-config"
PAL_TEST_CONFIG_SHA256_PREFIX = bytes.fromhex("FB7E1B4715060B78BAF03003C07846C4")


def build_caps() -> bytes:
    """Capability grant & strict ambient-BIF denial fixture."""
    b = BeamBuilder("caps")
    b.export("main", 0, 2)
    b.export("try_os_cmd", 0, 30)
    b.export("try_file_open", 0, 32)
    b.export("try_tcp_connect", 0, 34)

    hello_hash = b.lit(PAL_TEST_HELLO_SHA256_PREFIX)
    hello_data = b.lit(PAL_TEST_HELLO_BYTES)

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

    # 3. rbt_cap:pkg_open_bin(hello.txt SHA-256 prefix) -> {ok, Handle, 15}
    b.move(hello_hash, X(0))
    b.call_ext(1, "rbt_cap", "pkg_open_bin")
    b.is_tuple(9, X(0))
    b.test_arity(9, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(9, X(1), b.A("ok"))
    b.get_tuple_element(X(0), 1, Y(0))
    b.is_integer(9, Y(0))
    b.get_tuple_element(X(0), 2, Y(1))
    b.is_eq_exact(9, Y(1), I(len(PAL_TEST_HELLO_BYTES)))

    # 3b. Stream-read "from-packages-1" and close the asset handle
    b.gc_bif3(9, 0, "rbt_cap", "pkg_read", Y(0), I(0), I(len(PAL_TEST_HELLO_BYTES)), X(0))
    b.is_eq_exact(9, X(0), hello_data)
    b.bif1(9, "rbt_cap", "pkg_close", Y(0), X(0))
    b.is_eq_exact(9, X(0), b.A("ok"))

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
    hash16_ok = b.lit(PAL_TEST_HELLO_SHA256_PREFIX)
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


def _build_w3_litt_module(mod_name: str, mode: str) -> bytes:
    """Emit a module with RFC 1950/1951 zlib-compressed LitT (stored/fixed/dynamic)."""
    b = BeamBuilder(mod_name)
    b.litt_compress = mode
    b.export("main", 0, 2)

    # High-order byte values (0xC0..0xF0) cost 9 bits in fixed Huffman vs 3 bits in
    # dynamic Huffman, so zlib level=9 genuinely emits btype=2 while keeping the entire
    # decoded literal table well inside BEAM_MAX_LIT_WORDS (128 words).
    big_bin = b.lit(b"rbt-os-beam-wave3-zlib-inflate--" * 2)  # 64 bytes
    tup_lit = b.lit((AtomRef("zlib_ok"), 314, [10, 20, 30], AtomRef(mode)))
    alpha = [0xC0, 0xC1, 0xC2, 0xC3, 0xD0, 0xD1, 0xE0, 0xF0]
    for k in range(8):
        s = bytes(alpha[(i * i * 3 + i * 5 + k * 7) % len(alpha)] for i in range(64))
        b.lit(s)

    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(1, 0)
    b.move(big_bin, X(0))
    b.bif1(9, "erlang", "byte_size", X(0), Y(0))  # 64
    b.move(tup_lit, X(0))
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(9, X(1), b.A("zlib_ok"))
    b.get_tuple_element(X(0), 1, X(1))            # 314
    b.gc_bif2(9, 2, "erlang", "+", Y(0), X(1), X(1))  # 378
    b.put_tuple2(X(0), [b.A("ok"), X(1)])         # {ok, 378}
    b.deallocate(1)
    b.ret()

    b.label(9)
    b.badmatch(X(0))
    b.int_code_end()
    return b.build()


def build_w3_litt_stored() -> bytes:
    return _build_w3_litt_module("w3_litt_stored", "stored")


def build_w3_litt_fixed() -> bytes:
    return _build_w3_litt_module("w3_litt_fixed", "fixed")


def build_w3_litt_dynamic() -> bytes:
    return _build_w3_litt_module("w3_litt_dynamic", "dynamic")


def build_w3_features() -> bytes:
    """Wave 3 opcode fixture: swap, make_fun3/call_fun/call_fun2 closures + GC,
    and binary matching (bs_start_match2/3/4, bs_get_integer2, bs_get_binary2,
    bs_skip_bits2, bs_test_tail2, bs_match).
    """
    b = BeamBuilder("w3_features")
    b.export("main", 0, 2)
    b.export("swap_test", 0, 10)
    b.export("closure_gc", 0, 20)
    b.export("bad_arity", 0, 40)
    b.export("bad_fun", 0, 44)
    b.export("bin_match", 0, 50)
    b.export("bin_match_v27", 0, 70)
    b.export("gc_trash_loop", 1, 90)

    # Frame binary for bs_start_match* / bs_get_* / bs_match:
    # magic=0xCAFE (16b BE), ver=3 (8b), flags=0b101_00010 (5b=20, 3b=2),
    # le16=0x1234 (16b LE -> 0x34, 0x12), s16=-123 (16b BE signed),
    # skip=0xAA,0xBB, payload=b"rbt!" (4 bytes)
    frame_bytes = struct.pack(">HBB", 0xCAFE, 3, (20 << 3) | 2)
    frame_bytes += struct.pack("<H", 0x1234)
    frame_bytes += struct.pack(">h", -123)
    frame_bytes += b"\xAA\xBB" + b"rbt!"
    frame_lit = b.lit(frame_bytes)
    payload_lit = b.lit(b"rbt!")
    tag_bin_lit = b.lit(b"\x5A\x01\x02\x03\x04\x99\x88ok")
    ok_tail_lit = b.lit(b"ok")

    # Fun 0: add_env(X) -> X + Base + Extra (Base = integer, Extra = {tag, N})
    f_add_idx = b.fun_entry("-closure_gc/0-fun-0-", 1, 30, 2)
    # Fun 1: scale(X) -> X * Factor (Factor = integer)
    f_scale_idx = b.fun_entry("-closure_gc/0-fun-1-", 1, 34, 1)

    # main/0: runs swap_test + closure_gc + bin_match + bin_match_v27 -> {ok, sum}
    # swap_test = 100, closure_gc = 246, bin_match = 1000, bin_match_v27 = 200 -> 1546
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(1, 0)
    b.call(0, 10)
    b.move(X(0), Y(0))
    b.call(0, 20)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.call(0, 50)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.call(0, 70)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(1)
    b.ret()

    # swap_test/0 -> 100
    b.label(9)
    b.func_info("swap_test", 0)
    b.label(10)
    b.allocate(1, 0)
    b.move(I(10), X(0))
    b.move(I(90), X(1))
    b.swap(X(0), X(1))                         # X0=90, X1=10
    b.move(I(7), Y(0))
    b.swap(X(1), Y(0))                         # X1=7, Y0=10
    b.is_eq_exact(99, X(0), I(90))
    b.is_eq_exact(99, X(1), I(7))
    b.is_eq_exact(99, Y(0), I(10))
    b.gc_bif2(99, 1, "erlang", "+", X(0), Y(0), X(0))  # 100
    b.deallocate(1)
    b.ret()

    # closure_gc/0: builds closures capturing boxed tuple+list+binary, runs heavy GC,
    # verifies is_tuple(Fun) == false, calls via call_fun AND call_fun2 -> 246
    b.label(19)
    b.func_info("closure_gc", 0)
    b.label(20)
    b.allocate(2, 0)
    b.put_list(I(11), NIL(), X(2))
    b.put_list(I(22), X(2), X(2))
    b.put_tuple2(X(1), [b.A("cap"), I(100), X(2)])   # boxed env term {cap, 100, [22, 11]}
    b.move(I(20), X(0))
    b.make_fun3(f_add_idx, Y(0), [X(0), X(1)])       # Y0 = fun(X) -> X + 20 + 100
    # Ensure closure is NOT misidentified as a tuple
    b.is_tuple(21, Y(0))
    b.jump(99)
    b.label(21)
    # Build second closure: fun(X) -> X * 2
    b.move(I(2), X(3))
    b.make_fun3(f_scale_idx, Y(1), [X(3)])
    # Run heavy GC trash loop while both closures live in Y0, Y1
    b.move(I(120), X(0))
    b.call(1, 90)
    # Call Y0(3) via call_fun(1): 3 + 20 + 100 = 123
    b.move(I(3), X(0))
    b.move(Y(0), X(1))
    b.call_fun(1)
    # Call Y1(123) via call_fun2(safe, 1, Y1): 123 * 2 = 246
    b.call_fun2(b.A("safe"), 1, Y(1))
    b.deallocate(2)
    b.ret()

    # fun 0 body: add_env(X0, Base=X1, EnvTuple=X2) -> X0 + Base + elem(1, EnvTuple)
    b.label(29)
    b.func_info("-closure_gc/0-fun-0-", 3)
    b.label(30)
    b.is_tuple(99, X(2))
    b.test_arity(99, X(2), 3)
    b.get_tuple_element(X(2), 0, X(3))
    b.is_eq_exact(99, X(3), b.A("cap"))
    b.get_tuple_element(X(2), 1, X(3))         # 100
    b.get_tuple_element(X(2), 2, X(4))         # [22, 11]
    b.get_list(X(4), X(5), X(4))
    b.is_eq_exact(99, X(5), I(22))
    b.gc_bif2(99, 4, "erlang", "+", X(0), X(1), X(0))
    b.gc_bif2(99, 4, "erlang", "+", X(0), X(3), X(0))
    b.ret()

    # fun 1 body: scale(X0, Factor=X1) -> X0 * Factor
    b.label(33)
    b.func_info("-closure_gc/0-fun-1-", 2)
    b.label(34)
    b.gc_bif2(99, 2, "erlang", "*", X(0), X(1), X(0))
    b.ret()

    # bad_arity/0: calls 1-arg fun with 2 args -> exits {badarity, _}
    b.label(39)
    b.func_info("bad_arity", 0)
    b.label(40)
    b.move(I(5), X(0))
    b.make_fun3(f_scale_idx, X(2), [X(0)])
    b.move(I(1), X(0))
    b.move(I(2), X(1))
    b.call_fun(2)
    b.ret()

    # bad_fun/0: calls atom via call_fun -> exits {badfun, _}
    b.label(43)
    b.func_info("bad_fun", 0)
    b.label(44)
    b.move(b.A("not_a_fun"), X(0))
    b.call_fun(0)
    b.ret()

    # bin_match/0: exercises bs_start_match3, bs_get_integer2 (BE/LE/signed/unaligned),
    # bs_skip_bits2, bs_get_binary2 (fixed & all), bs_test_tail2 -> 1000
    b.label(49)
    b.func_info("bin_match", 0)
    b.label(50)
    b.allocate(1, 0)
    b.move(frame_lit, X(0))
    b.bs_start_match3(99, X(0), 1, X(1))
    # Match context must NOT look like a tuple
    b.is_tuple(51, X(1))
    b.jump(99)
    b.label(51)
    b.bs_get_integer2(99, X(1), 2, I(16), 1, 0, X(2))                   # 0xCAFE
    b.is_eq_exact(99, X(2), I(0xCAFE))
    b.bs_get_integer2(99, X(1), 2, I(8), 1, 0, X(2))                    # 3
    b.is_eq_exact(99, X(2), I(3))
    b.bs_get_integer2(99, X(1), 2, I(5), 1, 0, X(2))                    # 20 (unaligned)
    b.is_eq_exact(99, X(2), I(20))
    b.bs_get_integer2(99, X(1), 2, I(3), 1, 0, X(2))                    # 2 (unaligned)
    b.is_eq_exact(99, X(2), I(2))
    b.bs_get_integer2(99, X(1), 2, I(16), 1, BSF_LITTLE, X(2))          # 0x1234
    b.is_eq_exact(99, X(2), I(0x1234))
    b.bs_get_integer2(99, X(1), 2, I(16), 1, BSF_SIGNED, X(2))          # -123
    b.is_eq_exact(99, X(2), I(-123))
    b.bs_skip_bits2(99, X(1), I(2), 8, 0)                               # skip 0xAA, 0xBB
    b.bs_get_binary2(99, X(1), 2, I(4), 8, 0, X(3))                     # b"rbt!"
    b.is_eq_exact(99, X(3), payload_lit)
    b.bs_test_tail2(99, X(1), 0)
    # Also test bs_get_binary2(all) + bs_start_match2 on payload
    b.bs_start_match2(99, X(3), 4, 0, X(4))
    b.bs_skip_bits2(99, X(4), I(1), 8, 0)
    b.bs_get_binary2(99, X(4), 5, b.A("all"), 8, 0, X(5))
    b.bif1(99, "erlang", "byte_size", X(5), X(6))
    b.is_eq_exact(99, X(6), I(3))
    b.move(I(1000), X(0))
    b.deallocate(1)
    b.ret()

    # bin_match_v27/0: exercises bs_start_match4(no_fail) + OTP 27+ bs_match commands
    # including rollback check on failed match -> 200
    b.label(69)
    b.func_info("bin_match_v27", 0)
    b.label(70)
    b.move(tag_bin_lit, X(0))
    b.bs_start_match4(b.A("no_fail"), 1, X(0), X(1))
    # First attempt fails on =:= 0xFF and must roll back bit_pos to 0!
    b.bs_match(71, X(1), [
        b.A("ensure_at_least"), U(8), U(8),
        b.A("=:="), U(2), U(8), U(0xFF),
    ])
    b.jump(99)
    b.label(71)
    # Second attempt matches 0x5A, 4-byte binary, skips 16 bits, extracts tail "ok"
    b.bs_match(99, X(1), [
        b.A("ensure_at_least"), U(64), U(8),
        b.A("=:="), U(2), U(8), U(0x5A),
        b.A("integer"), U(2), U(0), U(32), U(1), X(2),
        b.A("skip"), U(16),
        b.A("get_tail"), U(3), U(8), X(3),
    ])
    b.is_eq_exact(99, X(2), I(0x01020304))
    b.is_eq_exact(99, X(3), ok_tail_lit)
    b.move(I(200), X(0))
    b.ret()

    # gc_trash_loop/1: allocates short-lived tuples/lists to force multiple GC cycles
    b.label(89)
    b.func_info("gc_trash_loop", 1)
    b.label(90)
    b.select_val(X(0), 92, [(I(0), 91)])
    b.label(91)
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(92)
    b.test_heap(12, 1)
    b.put_list(X(0), NIL(), X(2))
    b.put_list(I(99), X(2), X(2))
    b.put_tuple2(X(3), [b.A("junk"), X(0), X(2), payload_lit])
    b.move(NIL(), X(2))
    b.move(NIL(), X(3))
    b.gc_bif2(99, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 90)

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w4_features() -> bytes:
    """Wave 4 opcode fixture: get_hd/get_tl, trim/init_yregs,
    is_function/is_function2, and bs_create_bin (integer/binary/utf8/append)
    round-tripping with bs_match and GC safety.
    """
    b = BeamBuilder("w4_features")
    b.export("main", 0, 2)
    b.export("list_ops", 0, 10)
    b.export("stack_ops", 0, 20)
    b.export("fun_preds", 0, 30)
    b.export("bs_roundtrip", 0, 50)
    b.export("bs_bad_utf8", 0, 70)
    b.export("bs_short_bin", 0, 74)
    b.export("bs_private_append", 0, 80)

    lit_list = b.lit([10, 20, 30])
    rbt_lit = b.lit(b"rbt")
    xyz_lit = b.lit(b"XYZ!!")
    expected_utf8 = "A\u00e9\u20ac\U0001f600".encode("utf-8")  # 1+2+3+4 = 10 bytes
    utf8_lit = b.lit(expected_utf8)
    tail_expected = b.lit(b"rbtXYZ" + expected_utf8)

    f1_idx = b.fun_entry("-fun_preds/0-fun-0-", 1, 40, 1)
    f2_idx = b.fun_entry("-fun_preds/0-fun-1-", 2, 42, 0)

    # main/0 -> list_ops(60) + stack_ops(300) + fun_preds(100) + bs_roundtrip(1000) + bs_private_append(7) = 1467
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(1, 0)
    b.call(0, 10)
    b.move(X(0), Y(0))
    b.call(0, 20)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.call(0, 30)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.call(0, 50)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.call(0, 80)
    b.gc_bif2(99, 1, "erlang", "+", Y(0), X(0), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(1)
    b.ret()

    # list_ops/0: get_hd/get_tl on both heap list and LitT literal list -> 60
    b.label(9)
    b.func_info("list_ops", 0)
    b.label(10)
    b.get_hd(lit_list, X(0))                    # 10
    b.get_tl(lit_list, X(1))                    # [20, 30]
    b.get_hd(X(1), X(2))                        # 20
    b.get_tl(X(1), X(3))                        # [30]
    b.get_hd(X(3), X(4))                        # 30
    b.get_tl(X(3), X(5))                        # []
    b.is_nil(99, X(5))
    b.gc_bif2(99, 5, "erlang", "+", X(0), X(2), X(0))  # 30
    b.gc_bif2(99, 5, "erlang", "+", X(0), X(4), X(0))  # 60
    b.ret()

    # stack_ops/0: allocate(3), init_yregs, store Y0/Y1/Y2, trim(1, 2), verify shifted Y0/Y1 & CP -> 300
    b.label(19)
    b.func_info("stack_ops", 0)
    b.label(20)
    b.allocate(3, 0)
    b.move(I(999), Y(0))
    b.move(I(888), Y(1))
    b.move(I(200), Y(2))
    b.init_yregs([Y(0), Y(1)])
    b.is_nil(99, Y(0))
    b.is_nil(99, Y(1))
    b.move(I(100), Y(1))                        # Y0=nil, Y1=100, Y2=200
    b.trim(1, 2)                                # drops Y0; new Y0=100, new Y1=200
    b.is_eq_exact(99, Y(0), I(100))
    b.is_eq_exact(99, Y(1), I(200))
    b.call(0, 22)                               # verify CP stays intact across call
    b.gc_bif2(99, 1, "erlang", "+", Y(0), Y(1), X(0))  # 300
    b.deallocate(2)
    b.ret()

    b.label(21)
    b.func_info("stack_leaf", 0)
    b.label(22)
    b.move(I(0), X(0))
    b.ret()

    # fun_preds/0: is_function and is_function2 positive & negative checks -> 100
    b.label(29)
    b.func_info("fun_preds", 0)
    b.label(30)
    b.allocate(2, 0)
    b.move(I(42), X(0))
    b.make_fun3(f1_idx, Y(0), [X(0)])           # arity 1
    b.make_fun3(f2_idx, Y(1), [])               # arity 2
    b.put_tuple2(X(2), [b.A("not_fun"), I(1)])
    # Positive checks
    b.is_function(99, Y(0))
    b.is_function(99, Y(1))
    b.is_function2(99, Y(0), U(1))
    b.is_function2(99, Y(1), U(2))
    # Negative checks (must jump to next label!)
    b.is_function(31, X(2))
    b.jump(99)
    b.label(31)
    b.is_function(32, I(77))
    b.jump(99)
    b.label(32)
    b.is_function2(33, Y(0), U(2))
    b.jump(99)
    b.label(33)
    b.is_function2(34, Y(1), U(1))
    b.jump(99)
    b.label(34)
    b.is_function2(35, Y(0), I(-1))
    b.jump(99)
    b.label(35)
    b.is_function2(36, X(2), U(1))
    b.jump(99)
    b.label(36)
    b.move(I(100), X(0))
    b.deallocate(2)
    b.ret()

    b.label(39)
    b.func_info("-fun_preds/0-fun-0-", 1)
    b.label(40)
    b.gc_bif2(99, 2, "erlang", "+", X(0), X(1), X(0))
    b.ret()

    b.label(41)
    b.func_info("-fun_preds/0-fun-1-", 2)
    b.label(42)
    b.gc_bif2(99, 2, "erlang", "+", X(0), X(1), X(0))
    b.ret()

    # bs_roundtrip/0: construct binary with integer (BE/LE/signed), binary (all & sliced),
    # and UTF-8 (1/2/3/4 byte scalar values), then round-trip with bs_match -> 1000
    b.label(49)
    b.func_info("bs_roundtrip", 0)
    b.label(50)
    b.allocate(1, 0)
    b.move(rbt_lit, X(0))                       # heap binary copy
    b.move(xyz_lit, X(1))                       # heap binary copy
    b.bs_create_bin(b.A("no_fail"), 0, 2, 8, X(2), [
        b.A("integer"), U(0), U(1), U(0), I(0xB10C), U(16),
        b.A("integer"), U(1), U(1), U(BSF_LITTLE), I(0x1234), U(16),
        b.A("integer"), U(2), U(1), U(BSF_SIGNED), I(-7), U(8),
        b.A("binary"),  U(3), U(8), U(0), X(0), b.A("all"),
        b.A("binary"),  U(4), U(8), U(0), X(1), U(3),
        b.A("utf8"),    U(5), U(0), U(0), I(0x41), b.A("undefined"),
        b.A("utf8"),    U(6), U(0), U(0), I(0x00E9), b.A("undefined"),
        b.A("utf8"),    U(7), U(0), U(0), I(0x20AC), b.A("undefined"),
        b.A("utf8"),    U(8), U(0), U(0), I(0x1F600), b.A("undefined"),
    ])
    # Expected total length: 2 + 2 + 1 + 3 + 3 + 10 = 21 bytes
    b.bif1(99, "erlang", "byte_size", X(2), X(3))
    b.is_eq_exact(99, X(3), I(21))
    b.bs_start_match4(b.A("no_fail"), 3, X(2), X(3))
    b.bs_match(99, X(3), [
        b.A("integer"), U(4), U(0), U(16), U(1), X(4),
        b.A("integer"), U(5), U(BSF_LITTLE), U(16), U(1), X(5),
        b.A("integer"), U(6), U(BSF_SIGNED), U(8), U(1), X(6),
        b.A("binary"),  U(7), U(0), U(3), U(8), X(7),
        b.A("binary"),  U(8), U(0), U(3), U(8), X(8),
        b.A("get_tail"), U(9), U(8), X(9),
    ])
    b.is_eq_exact(99, X(4), I(0xB10C))
    b.is_eq_exact(99, X(5), I(0x1234))
    b.is_eq_exact(99, X(6), I(-7))
    b.is_eq_exact(99, X(7), rbt_lit)
    b.is_eq_exact(99, X(8), b.lit(b"XYZ"))
    b.is_eq_exact(99, X(9), utf8_lit)
    # Also verify full tail concat matches
    b.bs_match(99, X(3), [])
    b.bs_start_match4(b.A("no_fail"), 3, X(2), X(3))
    b.bs_match(99, X(3), [
        b.A("skip"), U(40),
        b.A("get_tail"), U(4), U(8), X(4),
    ])
    b.is_eq_exact(99, X(4), tail_expected)
    b.move(I(1000), X(0))
    b.deallocate(1)
    b.ret()

    # bs_bad_utf8/0: surrogate 0xD800 rejected with {badarg, [{w4_features, bs_bad_utf8, 0}]}
    b.label(69)
    b.func_info("bs_bad_utf8", 0)
    b.label(70)
    b.bs_create_bin(b.A("no_fail"), 0, 0, 8, X(0), [
        b.A("utf8"), U(0), U(0), U(0), I(0xD800), b.A("undefined"),
    ])
    b.ret()

    # bs_short_bin/0: requesting 10 bytes from 3-byte binary jumps to fail label -> {ok, fail_ok}
    b.label(73)
    b.func_info("bs_short_bin", 0)
    b.label(74)
    b.move(rbt_lit, X(0))
    b.bs_create_bin(F(75), 0, 1, 8, X(1), [
        b.A("binary"), U(0), U(8), U(0), X(0), U(10),
    ])
    b.jump(99)
    b.label(75)
    b.put_tuple2(X(0), [b.A("ok"), b.A("fail_ok")])
    b.ret()

    # bs_private_append/0: appends byte 7 to heap binary -> verifies exact binary -> returns 7
    b.label(79)
    b.func_info("bs_private_append", 0)
    b.label(80)
    b.move(rbt_lit, X(0))
    b.bs_create_bin(b.A("no_fail"), 0, 1, 8, X(1), [
        b.A("private_append"), U(0), U(8), U(0), X(0), b.A("all"),
        b.A("integer"), U(1), U(1), U(0), I(7), U(8),
    ])
    b.is_eq_exact(99, X(1), b.lit(b"rbt\x07"))
    b.move(I(7), X(0))
    b.ret()

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w4_arena_grow() -> bytes:
    """Wave 4 dynamic arena growth & capability cap enforcement fixture.
    Each list element is {Idx, Bin16} (~8 words live including cons cell):
      - grow_ok/0: N=90 (~720 live words -> grows 3p -> 4p, returns {ok, 4005})
      - grow_multi/0: N=160 (~1280 live words -> grows 3p -> 4p -> 6p, returns {ok, 12720})
      - grow_overflow/0: N=300 (~2400 live words -> exceeds 6p/2048w cap -> heap_limit)
      - supervised_oom/0: monitors grow_overflow child and returns {'DOWN' Reason}
    """
    b = BeamBuilder("w4_arena_grow")
    b.export("grow_ok", 0, 2)
    b.export("grow_multi", 0, 6)
    b.export("grow_overflow", 0, 10)
    b.export("supervised_oom", 0, 14)
    b.export("build_live", 2, 22)
    b.export("sum_live", 2, 32)

    bin16 = b.lit(bytes(range(16)))  # 3 words per heap copy

    # grow_ok/0
    b.label(1)
    b.func_info("grow_ok", 0)
    b.label(2)
    b.allocate(0, 0)
    b.move(I(90), X(0))
    b.move(NIL(), X(1))
    b.call(2, 22)
    b.move(I(0), X(1))
    b.call(2, 32)
    b.put_tuple2(X(0), [b.A("ok"), X(0)])
    b.deallocate(0)
    b.ret()

    # grow_multi/0
    b.label(5)
    b.func_info("grow_multi", 0)
    b.label(6)
    b.allocate(0, 0)
    b.move(I(160), X(0))
    b.move(NIL(), X(1))
    b.call(2, 22)
    b.move(I(0), X(1))
    b.call(2, 32)
    b.put_tuple2(X(0), [b.A("ok"), X(0)])
    b.deallocate(0)
    b.ret()

    # grow_overflow/0
    b.label(9)
    b.func_info("grow_overflow", 0)
    b.label(10)
    b.move(I(300), X(0))
    b.move(NIL(), X(1))
    b.call_only(2, 22)

    # supervised_oom/0: spawns monitored grow_overflow/0, returns DOWN Reason
    b.label(13)
    b.func_info("supervised_oom", 0)
    b.label(14)
    b.allocate(1, 0)
    b.move(b.A("w4_arena_grow"), X(0))
    b.move(b.A("grow_overflow"), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "erlang", "spawn_monitor")
    b.get_tuple_element(X(0), 1, Y(0))          # Ref
    b.label(15)
    b.loop_rec(17, X(0))
    b.is_tuple(16, X(0))
    b.test_arity(16, X(0), 5)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(16, X(1), b.A("DOWN"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(16, X(1), Y(0))
    b.get_tuple_element(X(0), 4, X(0))          # Reason
    b.remove_message()
    b.deallocate(1)
    b.ret()
    b.label(16)
    b.loop_rec_end(15)
    b.label(17)
    b.wait(15)

    # build_live(N, Acc): prepends {N-1, Bin16} onto Acc until N == 0
    b.label(21)
    b.func_info("build_live", 2)
    b.label(22)
    b.select_val(X(0), 24, [(I(0), 23)])
    b.label(23)
    b.move(X(1), X(0))
    b.ret()
    b.label(24)
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.move(bin16, X(2))
    b.put_tuple2(X(3), [X(0), X(2)])
    b.put_list(X(3), X(1), X(1))
    b.move(NIL(), X(2))
    b.move(NIL(), X(3))
    b.call_only(2, 22)

    # sum_live(List, Acc): verifies every element's binary byte_size == 16 and sums indices
    b.label(31)
    b.func_info("sum_live", 2)
    b.label(32)
    b.is_nil(34, X(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(34)
    b.get_hd(X(0), X(2))
    b.get_tl(X(0), X(0))
    b.is_tuple(99, X(2))
    b.test_arity(99, X(2), 2)
    b.get_tuple_element(X(2), 0, X(3))
    b.get_tuple_element(X(2), 1, X(4))
    b.bif1(99, "erlang", "byte_size", X(4), X(4))
    b.is_eq_exact(99, X(4), I(16))
    b.gc_bif2(99, 4, "erlang", "+", X(1), X(3), X(1))
    b.call_only(2, 32)

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w5_maps() -> bytes:
    """Wave 5 fixture: put_map_assoc (154), is_map (156), get_map_elements (157),
    MAP_EXT literal maps, GC survival, dynamic arena growth survival, badmap."""
    b = BeamBuilder("w5_maps")
    b.export("main", 0, 2)
    b.export("badmap_put", 0, 22)
    b.export("badmap_get", 0, 26)
    b.export("badmap_fail", 0, 30)
    b.export("map_grow", 0, 36)

    lit_empty_map = b.lit({})
    lit_const_map = b.lit({AtomRef("x"): 40, AtomRef("y"): b"ok"})
    lit_hi = b.lit(b"hi")
    lit_tuple_key = b.lit((AtomRef("k"), 1))
    lit_16b = b.lit(b"0123456789abcdef")

    # main/0 -> {ok, 279}
    #   a=100, b=20, c=7, sz_hi=2, msz=4, n=4, sentinel_bonus=100, lx=40, lsz_ok=2 -> 279
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(4, 0)

    # M0 = #{a => 10, b => 20, {k, 1} => <<"hi">>}
    b.put_map_assoc(0, lit_empty_map, X(0), 0, [
        (b.A("a"), I(10)),
        (b.A("b"), I(20)),
        (lit_tuple_key, lit_hi),
    ])
    # Verify is_map(M0) true, is_tuple(M0) false, is_map({1,2}) false
    b.is_map(99, X(0))
    b.is_tuple(4, X(0))
    b.jump(99)
    b.label(4)
    b.put_tuple2(X(1), [I(1), I(2)])
    b.is_map(5, X(1))
    b.jump(99)
    b.label(5)
    b.bif1(99, "erlang", "is_map", X(0), X(2))
    b.is_eq_exact(99, X(2), b.A("true"))
    b.bif1(99, "erlang", "is_map", X(1), X(2))
    b.is_eq_exact(99, X(2), b.A("false"))

    # M1 = M0#{a => 100, c => 5, c => 7}  (overwrite + duplicate key in same list)
    b.put_map_assoc(0, X(0), Y(0), 1, [
        (b.A("a"), I(100)),
        (b.A("c"), I(5)),
        (b.A("c"), I(7)),
    ])
    b.bif1(99, "erlang", "map_size", Y(0), Y(1))
    b.is_eq_exact(99, Y(1), I(4))

    # Build nested map inside Y(0) and run gc_churn to trigger multiple Cheney GCs
    b.put_map_assoc(0, lit_empty_map, X(0), 0, [(b.A("n"), I(4))])
    b.put_map_assoc(0, Y(0), Y(0), 1, [(b.A("sub"), X(0))])
    b.move(I(250), X(0))
    b.call(1, 16)  # gc_churn(250) -> forces multiple GC runs while Y(0) is live

    # Extract multiple elements from GC-survived map Y(0)
    b.get_map_elements(99, Y(0), [
        (b.A("a"), X(1)),
        (b.A("b"), X(2)),
        (b.A("c"), X(3)),
        (lit_tuple_key, X(4)),
        (b.A("sub"), X(5)),
    ])
    b.bif1(99, "erlang", "byte_size", X(4), X(4))
    b.get_map_elements(99, X(5), [(b.A("n"), X(5))])
    b.gc_bif2(99, 6, "erlang", "+", X(1), X(2), X(6))
    b.gc_bif2(99, 7, "erlang", "+", X(6), X(3), X(6))
    b.gc_bif2(99, 7, "erlang", "+", X(6), X(4), X(6))
    b.gc_bif2(99, 7, "erlang", "+", X(6), X(5), X(6))
    b.gc_bif2(99, 7, "erlang", "+", X(6), Y(1), Y(2))

    # Atomic non-clobber check: missing key must NOT overwrite X(7) sentinel 999
    b.move(I(999), X(7))
    b.get_map_elements(6, Y(0), [
        (b.A("a"), X(7)),
        (b.A("missing"), X(8)),
    ])
    b.jump(99)
    b.label(6)
    b.is_eq_exact(99, X(7), I(999))
    b.gc_bif2(99, 0, "erlang", "+", Y(2), I(100), Y(2))

    # Extract directly from z=4 literal MAP_EXT map
    b.get_map_elements(99, lit_const_map, [
        (b.A("x"), X(1)),
        (b.A("y"), X(2)),
    ])
    b.bif1(99, "erlang", "byte_size", X(2), X(2))
    b.gc_bif2(99, 3, "erlang", "+", X(1), X(2), X(3))
    b.gc_bif2(99, 4, "erlang", "+", Y(2), X(3), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(4)
    b.ret()

    # gc_churn(N): allocates short-lived 4-word tuples until N == 0
    b.label(15)
    b.func_info("gc_churn", 1)
    b.label(16)
    b.is_eq_exact(18, X(0), I(0))
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(18)
    b.test_heap(8, 1)
    b.put_tuple2(X(1), [X(0), I(1), I(2), I(3)])
    b.gc_bif2(99, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 16)

    # badmap_put/0: put_map_assoc with Fail=0 on non-map integer 42
    b.label(21)
    b.func_info("badmap_put", 0)
    b.label(22)
    b.move(I(42), X(0))
    b.put_map_assoc(0, X(0), X(0), 1, [(b.A("a"), I(1))])
    b.ret()

    # badmap_get/0: get_map_elements with Fail=0 on non-map tuple {1,2}
    b.label(25)
    b.func_info("badmap_get", 0)
    b.label(26)
    b.put_tuple2(X(0), [I(1), I(2)])
    b.get_map_elements(0, X(0), [(b.A("a"), X(1))])
    b.ret()

    # badmap_fail/0: put_map_assoc with Fail label on atom not_a_map -> {ok, caught}
    b.label(29)
    b.func_info("badmap_fail", 0)
    b.label(30)
    b.put_map_assoc(32, b.A("not_a_map"), X(0), 0, [(b.A("a"), I(1))])
    b.jump(99)
    b.label(32)
    b.put_tuple2(X(0), [b.A("ok"), b.A("caught")])
    b.ret()

    # map_grow/0: holds a live map while building a 100-item list forcing 3p -> 4p growth
    # Returns {ok, 107} (val 7 from map + 100 list items)
    b.label(35)
    b.func_info("map_grow", 0)
    b.label(36)
    b.allocate(2, 0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [(b.A("v"), I(7)), (b.A("tag"), lit_16b)])
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 42)  # build_big(100, [])
    b.move(X(0), Y(1))
    b.get_map_elements(99, Y(0), [(b.A("v"), X(1)), (b.A("tag"), X(2))])
    b.bif1(99, "erlang", "byte_size", X(2), X(2))
    b.is_eq_exact(99, X(2), I(16))
    b.gc_bif2(99, 2, "erlang", "+", X(1), I(100), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(2)
    b.ret()

    # build_big(N, Acc): retains N 2-tuples + 16B binary (forces arena growth 3p -> 4p)
    b.label(41)
    b.func_info("build_big", 2)
    b.label(42)
    b.is_eq_exact(44, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(44)
    b.test_heap(8, 2)
    b.put_tuple2(X(2), [X(0), lit_16b])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 42)

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w5_caps() -> bytes:
    """Wave 5 fixture: rbt_cap:pkg_read/3, pkg_close/1, log/1."""
    b = BeamBuilder("w5_caps")
    b.export("main", 0, 2)
    b.export("smoke", 0, 22)
    b.export("badarg_read", 0, 32)
    b.export("badarg_log", 0, 36)
    b.export("revoked_read", 0, 40)
    b.export("revoked_close", 0, 44)
    b.export("revoked_log", 0, 48)

    lit_hello_hash = b.lit(PAL_TEST_HELLO_SHA256_PREFIX)
    lit_chunk1 = b.lit(PAL_TEST_HELLO_BYTES[:8])
    lit_chunk2 = b.lit(PAL_TEST_HELLO_BYTES[8:])
    lit_hello = b.lit(b"hello")
    lit_part = b.lit(b"beam")
    lit_bad_ctrl = b.lit(bytes([1, 2]))
    lit_big_257 = b.lit(b"A" * 257)
    lit_smoke_log = b.lit(b"beam w5 ok\n")
    lit_ctrl7 = b.lit(bytes([7]))

    # main/0 -> {ok, verified}
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(2, 0)
    # Open pal-test hello.txt ("from-packages-1", 15 bytes) via 128-bit hash
    b.move(lit_hello_hash, X(0))
    b.call_ext(1, "rbt_cap", "pkg_open_bin")
    b.is_tuple(99, X(0))
    b.test_arity(99, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(99, X(1), b.A("ok"))
    b.get_tuple_element(X(0), 1, Y(0))  # handle
    b.get_tuple_element(X(0), 2, Y(1))  # size (15)
    b.is_eq_exact(99, Y(1), I(len(PAL_TEST_HELLO_BYTES)))

    # Chunk 1: offset=0, max_len=8 -> <<"from-pac">>
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), I(0), I(8), X(0))
    b.is_eq_exact(99, X(0), lit_chunk1)

    # Chunk 2: offset=8, max_len=16 -> <<"kages-1">> (7 bytes, partial at EOF)
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), I(8), I(16), X(0))
    b.is_eq_exact(99, X(0), lit_chunk2)

    # Read at EOF -> <<>>
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), Y(1), I(8), X(0))
    b.bif1(99, "erlang", "byte_size", X(0), X(0))
    b.is_eq_exact(99, X(0), I(0))

    # Bad handle / negative offset / oversized max_len -> {error, einval}
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", I(0), I(0), I(4), X(0))
    b.test_arity(99, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("error"))
    b.is_eq_exact(99, X(2), b.A("einval"))

    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), I(-1), I(4), X(0))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(2), b.A("einval"))

    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), I(0), I(257), X(0))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(2), b.A("einval"))

    # Close handle -> ok
    b.bif1(99, "rbt_cap", "pkg_close", Y(0), X(0))
    b.is_eq_exact(99, X(0), b.A("ok"))

    # Stale handle read & close -> {error, enoent}
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), I(0), I(4), X(0))
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("error"))
    b.is_eq_exact(99, X(2), b.A("enoent"))

    b.bif1(99, "rbt_cap", "pkg_close", Y(0), X(0))
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("error"))
    b.is_eq_exact(99, X(2), b.A("enoent"))

    # Log binary -> ok
    b.bif1(99, "rbt_cap", "log", lit_hello, X(0))
    b.is_eq_exact(99, X(0), b.A("ok"))

    # Log nested printable iodata: [<<"beam">>, 32, [119, 53], 10]
    b.put_list(I(53), NIL(), X(1))
    b.put_list(I(119), X(1), X(1))
    b.put_list(I(10), NIL(), X(2))
    b.put_list(X(1), X(2), X(2))
    b.put_list(I(32), X(2), X(2))
    b.put_list(lit_part, X(2), X(2))
    b.bif1(99, "rbt_cap", "log", X(2), X(0))
    b.is_eq_exact(99, X(0), b.A("ok"))

    # Non-printable byte -> {error, einval}
    b.bif1(99, "rbt_cap", "log", lit_bad_ctrl, X(0))
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("error"))
    b.is_eq_exact(99, X(2), b.A("einval"))

    # Oversized (> 256 bytes) -> {error, too_large}
    b.bif1(99, "rbt_cap", "log", lit_big_257, X(0))
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("error"))
    b.is_eq_exact(99, X(2), b.A("too_large"))

    b.put_tuple2(X(0), [b.A("ok"), b.A("verified")])
    b.deallocate(2)
    b.ret()

    # smoke/0: live pal-probe smoke check against pal-test hello.txt & log_cap
    b.label(21)
    b.func_info("smoke", 0)
    b.label(22)
    b.allocate(2, 0)
    b.move(lit_hello_hash, X(0))
    b.call_ext(1, "rbt_cap", "pkg_open_bin")
    b.is_tuple(99, X(0))
    b.test_arity(99, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(99, X(1), b.A("ok"))
    b.get_tuple_element(X(0), 1, Y(0))  # handle
    b.get_tuple_element(X(0), 2, Y(1))  # size (15)
    b.is_eq_exact(99, Y(1), I(len(PAL_TEST_HELLO_BYTES)))
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), I(0), I(8), X(0))
    b.is_eq_exact(99, X(0), lit_chunk1)
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), I(8), I(16), X(0))
    b.is_eq_exact(99, X(0), lit_chunk2)
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), Y(1), I(8), X(0))
    b.bif1(99, "erlang", "byte_size", X(0), X(0))
    b.is_eq_exact(99, X(0), I(0))
    b.bif1(99, "rbt_cap", "pkg_close", Y(0), X(0))
    b.is_eq_exact(99, X(0), b.A("ok"))
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", Y(0), I(0), I(4), X(0))
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("error"))
    b.is_eq_exact(99, X(2), b.A("enoent"))
    b.bif1(99, "rbt_cap", "pkg_close", Y(0), X(0))
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("error"))
    b.is_eq_exact(99, X(2), b.A("enoent"))
    b.bif1(99, "rbt_cap", "log", lit_smoke_log, X(0))
    b.is_eq_exact(99, X(0), b.A("ok"))
    b.gc_bif3(99, 0, "rbt_cap", "pkg_read", I(0), I(0), I(8), X(0))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), b.A("einval"))
    b.bif1(99, "rbt_cap", "pkg_close", I(0), X(0))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), b.A("einval"))
    b.bif1(99, "rbt_cap", "log", lit_ctrl7, X(0))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), b.A("einval"))
    b.put_tuple2(X(0), [b.A("ok"), b.A("smoke_ok")])
    b.deallocate(2)
    b.ret()

    # badarg_read/0: non-integer handle -> crashes badarg
    b.label(31)
    b.func_info("badarg_read", 0)
    b.label(32)
    b.gc_bif3(0, 0, "rbt_cap", "pkg_read", b.A("bad"), I(0), I(4), X(0))
    b.ret()

    # badarg_log/0: non-iodata integer -> crashes badarg
    b.label(35)
    b.func_info("badarg_log", 0)
    b.label(36)
    b.bif1(0, "rbt_cap", "log", I(12345), X(0))
    b.ret()

    # revoked_read/0: returns {error, Reason} without crashing
    b.label(39)
    b.func_info("revoked_read", 0)
    b.label(40)
    b.gc_bif3(0, 0, "rbt_cap", "pkg_read", I(7), I(0), I(4), X(0))
    b.ret()

    # revoked_close/0: returns {error, Reason} without crashing
    b.label(43)
    b.func_info("revoked_close", 0)
    b.label(44)
    b.bif1(0, "rbt_cap", "pkg_close", I(7), X(0))
    b.ret()

    # revoked_log/0: returns {error, Reason} without crashing
    b.label(47)
    b.func_info("revoked_log", 0)
    b.label(48)
    b.bif1(0, "rbt_cap", "log", lit_hello, X(0))
    b.ret()

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w6_maps() -> bytes:
    """Wave 6 fixture: put_map_exact (155), has_map_fields (158),
    maps:get/2, maps:is_key/2, maps:put/3, maps:size/1, immutability,
    {badkey, K} / {badmap, M} traces, GC and dynamic arena growth survival."""
    b = BeamBuilder("w6_maps")
    b.export("main", 0, 2)
    b.export("badkey_exact", 0, 22)
    b.export("badkey_exact_boxed", 0, 26)
    b.export("badmap_exact", 0, 30)
    b.export("badkey_get", 0, 34)
    b.export("badmap_get", 0, 38)
    b.export("badmap_is_key", 0, 42)
    b.export("badmap_put", 0, 46)
    b.export("badmap_size", 0, 50)
    b.export("maps_unknown", 0, 54)
    b.export("map_grow", 0, 58)
    b.export("put_gcbif3_gc", 0, 66)

    lit_empty_map = b.lit({})
    lit_tuple_key = b.lit((AtomRef("k"), 1))
    lit_miss_key = b.lit((AtomRef("no"), 9))
    lit_const_map = b.lit({
        AtomRef("x"): 11,
        AtomRef("y"): 22,
    })
    lit_16b = b.lit(b"0123456789abcdef")

    # main/0: exercises put_map_exact, has_map_fields, immutability, maps BIFs, GC
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(4, 0)

    # M0 = #{a => 10, b => 20, {k, 1} => 30} stored in Y(0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [
        (b.A("a"), I(10)),
        (b.A("b"), I(20)),
        (lit_tuple_key, I(30)),
    ])

    # has_map_fields hit on heap map Y(0) (multiple keys including tuple literal)
    b.has_map_fields(99, Y(0), [b.A("a"), lit_tuple_key])
    # has_map_fields hit on z=4 literal MAP_EXT map
    b.has_map_fields(99, lit_const_map, [b.A("x"), b.A("y")])

    # has_map_fields miss on missing key -> jumps to label 4
    b.has_map_fields(4, Y(0), [b.A("a"), b.A("missing")])
    b.jump(99)
    b.label(4)

    # has_map_fields miss on non-map -> jumps to label 5
    b.has_map_fields(5, I(123), [b.A("a")])
    b.jump(99)
    b.label(5)

    # M1 = M0#{a := 100, a := 105, {k, 1} := 200} (exact update, duplicate key last-write-wins)
    b.put_map_exact(99, Y(0), Y(1), 0, [
        (b.A("a"), I(100)),
        (b.A("a"), I(105)),
        (lit_tuple_key, I(200)),
    ])

    # Strict immutability check: M0 in Y(0) must still have a=>10, b=>20, {k,1}=>30
    b.get_map_elements(99, Y(0), [
        (b.A("a"), X(1)),
        (b.A("b"), X(2)),
        (lit_tuple_key, X(3)),
    ])
    b.is_eq_exact(99, X(1), I(10))
    b.is_eq_exact(99, X(2), I(20))
    b.is_eq_exact(99, X(3), I(30))

    # put_map_exact directly from z=4 literal MAP_EXT map: #{x := 50}
    b.put_map_exact(0, lit_const_map, Y(2), 0, [(b.A("x"), I(50))])
    b.get_map_elements(99, lit_const_map, [(b.A("x"), X(1))])
    b.is_eq_exact(99, X(1), I(11))  # literal untouched

    # put_map_exact with Fail != 0 on missing key leaves dst sentinel intact
    b.move(I(777), X(4))
    b.put_map_exact(6, Y(0), X(4), 5, [(b.A("a"), I(1)), (b.A("nope"), I(2))])
    b.jump(99)
    b.label(6)
    b.is_eq_exact(99, X(4), I(777))

    # put_map_exact with Fail != 0 on non-map leaves dst sentinel intact
    b.put_map_exact(7, b.A("not_a_map"), X(4), 5, [(b.A("a"), I(1))])
    b.jump(99)
    b.label(7)
    b.is_eq_exact(99, X(4), I(777))

    # maps:size/1 on M1 -> 3
    b.move(Y(1), X(0))
    b.call_ext(1, "maps", "size")
    b.is_eq_exact(99, X(0), I(3))

    # maps:is_key/2 hit (tuple key) -> true, miss -> false
    b.move(lit_tuple_key, X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "is_key")
    b.is_eq_exact(99, X(0), b.A("true"))

    b.move(b.A("nope"), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "is_key")
    b.is_eq_exact(99, X(0), b.A("false"))

    # maps:put/3: insert new key c => 40, update b => 25, preserve M1 immutability
    b.move(b.A("c"), X(0))
    b.move(I(40), X(1))
    b.move(Y(1), X(2))
    b.call_ext(3, "maps", "put")
    b.move(b.A("b"), X(1))
    b.move(X(0), X(2))
    b.move(X(1), X(0))
    b.move(I(25), X(1))
    b.call_ext(3, "maps", "put")
    b.move(X(0), Y(3))

    # Verify M1 still has b=>20 and no key c
    b.move(b.A("b"), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(20))
    b.move(b.A("c"), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "is_key")
    b.is_eq_exact(99, X(0), b.A("false"))

    # Run gc_churn(250) to trigger multiple Cheney GCs while Y(0)..Y(3) are live
    b.move(I(250), X(0))
    b.call(1, 16)

    # Read surviving values via maps:get/2 and maps:size/1
    # Y(3) = #{a => 105, b => 25, {k,1} => 200, c => 40} (size 4)
    # Y(2) = #{x => 50, y => 22}
    # Y(0) = #{a => 10, b => 20, {k,1} => 30}
    b.move(b.A("a"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(105))

    b.move(lit_tuple_key, X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(200))

    b.move(b.A("c"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(40))

    b.move(b.A("b"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(25))

    b.move(b.A("x"), X(0))
    b.move(Y(2), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(50))

    b.move(Y(3), X(0))
    b.call_ext(1, "maps", "size")
    b.is_eq_exact(99, X(0), I(4))

    # Sum = 105 + 200 + 40 + 25 + 50 + 4 + 10 (from original M0.a) = 434
    b.move(b.A("a"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", X(0), I(424), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(4)
    b.ret()

    # gc_churn/1: allocates tuples in a loop to trigger multiple Cheney GCs
    b.label(15)
    b.func_info("gc_churn", 1)
    b.label(16)
    b.is_eq_exact(17, X(0), I(0))
    b.move(b.A("done"), X(0))
    b.ret()
    b.label(17)
    b.test_heap(8, 1)
    b.put_tuple2(X(1), [X(0), I(1), I(2), I(3)])
    b.gc_bif2(99, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 16)

    # badkey_exact/0: put_map_exact with Fail=0 on missing atom key 'missing'
    b.label(21)
    b.func_info("badkey_exact", 0)
    b.label(22)
    b.put_map_exact(0, lit_const_map, X(0), 0, [(b.A("missing"), I(1))])
    b.ret()

    # badkey_exact_boxed/0: put_map_exact with Fail=0 on missing tuple key {no, 9}
    b.label(25)
    b.func_info("badkey_exact_boxed", 0)
    b.label(26)
    b.put_map_exact(0, lit_const_map, X(0), 0, [(lit_miss_key, I(1))])
    b.ret()

    # badmap_exact/0: put_map_exact with Fail=0 on non-map integer 42
    b.label(29)
    b.func_info("badmap_exact", 0)
    b.label(30)
    b.put_map_exact(0, I(42), X(0), 0, [(b.A("a"), I(1))])
    b.ret()

    # badkey_get/0: maps:get(nope, #{x => 11, y => 22})
    b.label(33)
    b.func_info("badkey_get", 0)
    b.label(34)
    b.move(b.A("nope"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext_only(2, "maps", "get")

    # badmap_get/0: maps:get(a, not_a_map)
    b.label(37)
    b.func_info("badmap_get", 0)
    b.label(38)
    b.move(b.A("a"), X(0))
    b.move(b.A("not_a_map"), X(1))
    b.call_ext_only(2, "maps", "get")

    # badmap_is_key/0: maps:is_key(a, {1, 2})
    b.label(41)
    b.func_info("badmap_is_key", 0)
    b.label(42)
    b.move(b.A("a"), X(0))
    b.put_tuple2(X(1), [I(1), I(2)])
    b.call_ext_only(2, "maps", "is_key")

    # badmap_put/0: maps:put(a, 1, 99)
    b.label(45)
    b.func_info("badmap_put", 0)
    b.label(46)
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(I(99), X(2))
    b.call_ext_only(3, "maps", "put")

    # badmap_size/0: maps:size(bad)
    b.label(49)
    b.func_info("badmap_size", 0)
    b.label(50)
    b.move(b.A("bad"), X(0))
    b.call_ext_only(1, "maps", "size")

    # maps_unknown/0: unknown maps:* export fails closed with cap_denied
    b.label(53)
    b.func_info("maps_unknown", 0)
    b.label(54)
    b.call_ext_only(0, "maps", "unknown")

    # map_grow/0: survive dynamic arena growth (3p -> 4p) with put_map_exact + maps:put/3
    # Returns {ok, 149} (33 + 16 + 100)
    b.label(57)
    b.func_info("map_grow", 0)
    b.label(58)
    b.allocate(3, 0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [(b.A("v"), I(7)), (b.A("tag"), lit_16b)])
    b.put_map_exact(0, Y(0), Y(1), 0, [(b.A("v"), I(33))])
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 62)  # build_big(100, [])
    b.move(X(0), Y(2))
    b.has_map_fields(99, Y(1), [b.A("v"), b.A("tag")])
    b.move(b.A("v"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(7))  # original immutable
    b.move(b.A("v"), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "get")
    b.move(X(0), X(3))
    b.move(b.A("tag"), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "get")
    b.bif1(99, "erlang", "byte_size", X(0), X(0))
    b.gc_bif2(99, 4, "erlang", "+", X(3), X(0), X(1))
    b.gc_bif2(99, 2, "erlang", "+", X(1), I(100), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(3)
    b.ret()

    # build_big/2: builds a 100-element list of 4-tuples (> 512 words live)
    b.label(61)
    b.func_info("build_big", 2)
    b.label(62)
    b.is_eq_exact(63, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(63)
    b.test_heap(8, 2)
    b.put_tuple2(X(2), [X(0), I(1), I(2), I(3)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 62)

    # put_gcbif3_gc/0: exercises maps:put/3 via gc_bif3 when GC runs mid-call (live_x=0)
    b.label(65)
    b.func_info("put_gcbif3_gc", 0)
    b.label(66)
    b.allocate(2, 0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [(b.A("a"), I(1)), (b.A("b"), I(2))])
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 62)  # build_big(100, []) fills heap close to 3p cap
    b.move(X(0), Y(1))
    # Call maps:put(c, {hello, 42}, Y(0)) via gc_bif3 with live=0 (forces stack-root path on GC!)
    b.put_tuple2(X(1), [b.A("hello"), I(42)])
    b.gc_bif3(0, 0, "maps", "put", b.A("c"), X(1), Y(0), X(0))
    b.move(b.A("c"), X(1))
    b.move(X(0), X(2))
    b.move(X(1), X(0))
    b.move(X(2), X(1))
    b.call_ext(2, "maps", "get")
    b.get_tuple_element(X(0), 1, X(0))
    b.is_eq_exact(99, X(0), I(42))
    b.put_tuple2(X(0), [b.A("ok"), I(42)])
    b.deallocate(2)
    b.ret()

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w7_maps_stdlib() -> bytes:
    """Wave 7 fixture: maps:find/2, maps:remove/2, maps:keys/1, maps:values/1,
    maps:merge/2 on heap and z=4 literal maps, immutability, {badmap, M} traces,
    BEAM_MAP_MAX_PAIRS overflow on merge/2, GC survival, and dynamic arena growth."""
    b = BeamBuilder("w7_maps_stdlib")
    b.export("main", 0, 2)
    b.export("badmap_find", 0, 22)
    b.export("badmap_remove", 0, 26)
    b.export("badmap_keys", 0, 30)
    b.export("badmap_values", 0, 34)
    b.export("badmap_merge1", 0, 38)
    b.export("badmap_merge2", 0, 42)
    b.export("maps_unknown", 0, 46)
    b.export("merge_overflow", 0, 54)
    b.export("merge_exact_32", 0, 58)
    b.export("map_grow", 0, 66)
    b.export("gcbif_gc", 0, 70)

    lit_empty_map = b.lit({})
    lit_tuple_key = b.lit((AtomRef("k"), 1))
    lit_const_map = b.lit({
        AtomRef("x"): 11,
        AtomRef("y"): 22,
    })
    lit_merge_rhs = b.lit({
        AtomRef("y"): 222,
        AtomRef("z"): 33,
    })
    lit_16b = b.lit(b"0123456789abcdef")

    # main/0
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(7, 0)

    # M0 = #{a => 10, b => 20, {k, 1} => 30} in Y(0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [
        (b.A("a"), I(10)),
        (b.A("b"), I(20)),
        (lit_tuple_key, I(30)),
    ])

    # maps:find/2 on heap map: hit (atom + tuple key) and miss
    b.move(b.A("a"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "find")
    b.is_tuple(99, X(0))
    b.test_arity(99, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("ok"))
    b.is_eq_exact(99, X(2), I(10))

    b.move(lit_tuple_key, X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "find")
    b.move(X(0), Y(1))  # keep {ok, 30} live across GC

    b.move(b.A("missing"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "find")
    b.is_eq_exact(99, X(0), b.A("error"))

    # maps:find/2 on z=4 literal map & empty literal map
    b.move(b.A("x"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "find")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("ok"))
    b.is_eq_exact(99, X(2), I(11))

    b.move(b.A("nope"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "find")
    b.is_eq_exact(99, X(0), b.A("error"))

    b.move(b.A("a"), X(0))
    b.move(lit_empty_map, X(1))
    b.call_ext(2, "maps", "find")
    b.is_eq_exact(99, X(0), b.A("error"))

    # maps:remove/2: absent key returns identical map
    b.move(b.A("missing"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "remove")
    b.is_eq_exact(99, X(0), Y(0))

    # maps:remove/2: present key produces fresh map without key, original untouched
    b.move(b.A("b"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "remove")
    b.move(X(0), X(2))
    b.bif1(99, "erlang", "map_size", X(2), X(1))
    b.is_eq_exact(99, X(1), I(2))
    b.move(b.A("b"), X(0))
    b.move(X(2), X(1))
    b.call_ext(2, "maps", "is_key")
    b.is_eq_exact(99, X(0), b.A("false"))
    b.move(b.A("b"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "find")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(20))

    # maps:remove/2 on z=4 literal map (absent, partial remove, remove last -> #{})
    b.move(b.A("absent"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "remove")
    b.bif1(99, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(99, X(1), I(2))

    b.move(b.A("x"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "remove")
    b.move(X(0), Y(5))
    b.move(b.A("x"), X(0))
    b.move(Y(5), X(1))
    b.call_ext(2, "maps", "find")
    b.is_eq_exact(99, X(0), b.A("error"))
    b.move(b.A("x"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "find")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(11))  # literal untouched

    b.move(b.A("y"), X(0))
    b.move(Y(5), X(1))
    b.call_ext(2, "maps", "remove")
    b.move(X(0), Y(5))
    b.bif1(99, "erlang", "map_size", Y(5), X(1))
    b.is_eq_exact(99, X(1), I(0))
    b.move(Y(5), X(0))
    b.call_ext(1, "maps", "keys")
    b.is_nil(99, X(0))
    b.move(Y(5), X(0))
    b.call_ext(1, "maps", "values")
    b.is_nil(99, X(0))

    # maps:keys/1 & maps:values/1 on heap map and z=4 literal map (matching order)
    b.move(lit_empty_map, X(0))
    b.call_ext(1, "maps", "keys")
    b.is_nil(99, X(0))
    b.move(lit_empty_map, X(0))
    b.call_ext(1, "maps", "values")
    b.is_nil(99, X(0))

    b.move(Y(0), X(0))
    b.call_ext(1, "maps", "keys")
    b.move(X(0), Y(2))
    b.move(Y(0), X(0))
    b.call_ext(1, "maps", "values")
    b.move(X(0), Y(3))

    b.move(Y(2), X(0))
    b.move(Y(3), X(1))
    b.move(Y(0), X(2))
    b.call(3, 16)  # verify_kv(K0, V0, M0) == 3
    b.is_eq_exact(99, X(0), I(3))

    b.move(lit_const_map, X(0))
    b.call_ext(1, "maps", "keys")
    b.move(X(0), Y(5))
    b.move(lit_const_map, X(0))
    b.call_ext(1, "maps", "values")
    b.move(X(0), X(1))
    b.move(Y(5), X(0))
    b.move(lit_const_map, X(2))
    b.call(3, 16)  # verify_kv(KL, VL, lit_const_map) == 2
    b.is_eq_exact(99, X(0), I(2))

    # maps:merge/2: empty fast paths
    b.move(Y(0), X(0))
    b.move(lit_empty_map, X(1))
    b.call_ext(2, "maps", "merge")
    b.is_eq_exact(99, X(0), Y(0))

    b.move(lit_empty_map, X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "merge")
    b.is_eq_exact(99, X(0), Y(0))

    # maps:merge/2: heap + heap (second map wins on conflict, both inputs immutable)
    b.put_map_assoc(0, lit_empty_map, Y(5), 0, [(b.A("b"), I(200)), (b.A("c"), I(40))])
    b.move(Y(0), X(0))
    b.move(Y(5), X(1))
    b.call_ext(2, "maps", "merge")
    b.move(X(0), Y(4))
    b.bif1(99, "erlang", "map_size", Y(4), X(1))
    b.is_eq_exact(99, X(1), I(4))
    # Verify both inputs untouched
    b.move(b.A("b"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(20))
    b.move(b.A("b"), X(0))
    b.move(Y(5), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(200))

    # maps:merge/2: literal + literal (second wins: y=>222)
    b.move(lit_const_map, X(0))
    b.move(lit_merge_rhs, X(1))
    b.call_ext(2, "maps", "merge")
    b.move(X(0), Y(6))
    b.bif1(99, "erlang", "map_size", Y(6), X(1))
    b.is_eq_exact(99, X(1), I(3))
    b.move(b.A("y"), X(0))
    b.move(Y(6), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(222))
    # Check lit_const_map untouched
    b.move(b.A("y"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(22))

    # maps:merge/2: heap + literal
    b.move(Y(4), X(0))
    b.move(lit_merge_rhs, X(1))
    b.call_ext(2, "maps", "merge")
    b.bif1(99, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(99, X(1), I(6))

    # maps:merge/2: literal + heap
    b.put_map_assoc(0, lit_empty_map, X(1), 0, [(b.A("x"), I(99))])
    b.move(lit_const_map, X(0))
    b.call_ext(2, "maps", "merge")
    b.move(X(0), X(1))
    b.move(b.A("x"), X(0))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(99))

    # Run gc_churn(250) with Y(0)..Y(6) live across multiple Cheney GCs
    b.move(I(250), X(0))
    b.call(1, 12)

    # Re-verify surviving structures after GC
    b.get_tuple_element(Y(1), 0, X(1))
    b.get_tuple_element(Y(1), 1, X(2))
    b.is_eq_exact(99, X(1), b.A("ok"))
    b.is_eq_exact(99, X(2), I(30))

    b.move(Y(2), X(0))
    b.move(Y(3), X(1))
    b.move(Y(0), X(2))
    b.call(3, 16)
    b.is_eq_exact(99, X(0), I(3))

    # Sum: a(10) + b_orig(20) + k1(30) + b_merged(200) + c(40) + lit_y_merged(222) = 522
    b.move(b.A("a"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.move(X(0), Y(5))  # 10

    b.move(b.A("b"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(5), X(0), Y(5))  # 30

    b.get_tuple_element(Y(1), 1, X(0))
    b.gc_bif2(99, 1, "erlang", "+", Y(5), X(0), Y(5))  # 60

    b.move(b.A("b"), X(0))
    b.move(Y(4), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(5), X(0), Y(5))  # 260

    b.move(b.A("c"), X(0))
    b.move(Y(4), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(5), X(0), Y(5))  # 300

    b.move(b.A("y"), X(0))
    b.move(Y(6), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(5), X(0), X(1))  # 522

    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(7)
    b.ret()

    # gc_churn/1: allocates dead 4-tuples to trigger multiple GC cycles
    b.label(11)
    b.func_info("gc_churn", 1)
    b.label(12)
    b.is_eq_exact(13, X(0), I(0))
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(13)
    b.test_heap(5, 1)
    b.put_tuple2(X(1), [X(0), I(1), I(2), I(3)])
    b.gc_bif2(99, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 12)

    # verify_kv/3: (Keys, Vals, Map) -> Count, verifies proper lists & matching order
    b.label(15)
    b.func_info("verify_kv", 3)
    b.label(16)
    b.is_nil(17, X(0))
    b.is_nil(99, X(1))
    b.move(I(0), X(0))
    b.ret()
    b.label(17)
    b.allocate(3, 3)
    b.get_list(X(0), X(3), Y(0))  # K, KRest
    b.get_list(X(1), Y(1), Y(2))  # V, VRest
    b.move(X(2), X(4))
    b.move(X(3), X(0))
    b.move(X(4), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), Y(1))
    b.move(Y(0), X(0))
    b.move(Y(2), X(1))
    b.move(X(4), X(2))
    b.call(3, 16)
    b.gc_bif2(99, 1, "erlang", "+", X(0), I(1), X(0))
    b.deallocate(3)
    b.ret()

    # Error-trace exports: {badmap, M} for all 5 BIFs (both args of merge/2)
    b.label(21)
    b.func_info("badmap_find", 0)
    b.label(22)
    b.move(b.A("k"), X(0))
    b.move(I(42), X(1))
    b.call_ext_only(2, "maps", "find")

    b.label(25)
    b.func_info("badmap_remove", 0)
    b.label(26)
    b.move(b.A("k"), X(0))
    b.move(b.A("nope"), X(1))
    b.call_ext_only(2, "maps", "remove")

    b.label(29)
    b.func_info("badmap_keys", 0)
    b.label(30)
    b.move(b.A("not_map"), X(0))
    b.call_ext_only(1, "maps", "keys")

    b.label(33)
    b.func_info("badmap_values", 0)
    b.label(34)
    b.move(b.A("bad_v"), X(0))
    b.call_ext_only(1, "maps", "values")

    b.label(37)
    b.func_info("badmap_merge1", 0)
    b.label(38)
    b.move(b.A("left_bad"), X(0))
    b.move(lit_empty_map, X(1))
    b.call_ext_only(2, "maps", "merge")

    b.label(41)
    b.func_info("badmap_merge2", 0)
    b.label(42)
    b.move(lit_empty_map, X(0))
    b.move(b.A("right_bad"), X(1))
    b.call_ext_only(2, "maps", "merge")

    # Unknown maps:* function -> fail closed with cap_denied
    b.label(45)
    b.func_info("maps_unknown", 0)
    b.label(46)
    b.call_ext_only(0, "maps", "unknown_w7")

    # build_range_map/3: (Cur, Limit, Acc) inserts Cur => Cur * 10 while Cur != Limit
    b.label(49)
    b.func_info("build_range_map", 3)
    b.label(50)
    b.is_eq_exact(51, X(0), X(1))  # if Cur != Limit, jump to step
    b.move(X(2), X(0))
    b.ret()
    b.label(51)
    b.allocate(2, 3)
    b.move(X(0), Y(0))
    b.move(X(1), Y(1))
    b.gc_bif2(99, 3, "erlang", "*", X(0), I(10), X(1))
    b.call_ext(3, "maps", "put")
    b.move(X(0), X(2))
    b.gc_bif2(99, 3, "erlang", "+", Y(0), I(1), X(0))
    b.move(Y(1), X(1))
    b.deallocate(2)
    b.call_only(3, 50)

    # merge_overflow/0: merges 1..20 (20 keys) with 21..33 (13 keys) -> 33 > 32 -> system_limit
    b.label(53)
    b.func_info("merge_overflow", 0)
    b.label(54)
    b.allocate(1, 0)
    b.move(I(1), X(0))
    b.move(I(21), X(1))
    b.move(lit_empty_map, X(2))
    b.call(3, 50)
    b.move(X(0), Y(0))
    b.move(I(21), X(0))
    b.move(I(34), X(1))
    b.move(lit_empty_map, X(2))
    b.call(3, 50)
    b.move(X(0), X(1))
    b.move(Y(0), X(0))
    b.deallocate(1)
    b.call_ext_only(2, "maps", "merge")

    # merge_exact_32/0: 20+12=32 disjoint succeeds, 20+20 (12 overlap)=28 succeeds -> {ok, 60}
    b.label(57)
    b.func_info("merge_exact_32", 0)
    b.label(58)
    b.allocate(2, 0)
    b.move(I(1), X(0))
    b.move(I(21), X(1))
    b.move(lit_empty_map, X(2))
    b.call(3, 50)
    b.move(X(0), Y(0))  # 1..20

    b.move(I(21), X(0))
    b.move(I(33), X(1))
    b.move(lit_empty_map, X(2))
    b.call(3, 50)
    b.move(X(0), X(1))
    b.move(Y(0), X(0))
    b.call_ext(2, "maps", "merge")
    b.bif1(99, "erlang", "map_size", X(0), Y(1))
    b.is_eq_exact(99, Y(1), I(32))

    b.move(I(9), X(0))
    b.move(I(29), X(1))
    b.move(lit_empty_map, X(2))
    b.call(3, 50)
    b.move(X(0), X(1))
    b.move(Y(0), X(0))
    b.call_ext(2, "maps", "merge")
    b.bif1(99, "erlang", "map_size", X(0), X(0))
    b.is_eq_exact(99, X(0), I(28))
    b.gc_bif2(99, 1, "erlang", "+", Y(1), X(0), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(2)
    b.ret()

    # build_big/2: builds a 100-element list of 4-tuples (> 512 words live)
    b.label(61)
    b.func_info("build_big", 2)
    b.label(62)
    b.is_eq_exact(63, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(63)
    b.test_heap(8, 2)
    b.put_tuple2(X(2), [X(0), I(1), I(2), I(3)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 62)

    # map_grow/0: forces dynamic arena growth (3p -> 4p) and runs all 5 BIFs across grown arena
    b.label(65)
    b.func_info("map_grow", 0)
    b.label(66)
    b.allocate(4, 0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [(b.A("v"), I(7)), (b.A("tag"), lit_16b)])
    b.put_map_assoc(0, lit_empty_map, Y(1), 0, [(b.A("v"), I(33)), (b.A("w"), I(44))])
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 62)  # build_big(100, []) -> triggers 3p -> 4p
    b.move(X(0), Y(2))

    b.move(Y(0), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "merge")
    b.move(X(0), Y(3))  # #{v => 33, tag => lit_16b, w => 44}

    # Verify immutability of Y(0)
    b.move(b.A("v"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "find")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(7))

    # Verify keys/values order on grown map
    b.move(Y(3), X(0))
    b.call_ext(1, "maps", "keys")
    b.move(X(0), Y(1))
    b.move(Y(3), X(0))
    b.call_ext(1, "maps", "values")
    b.move(X(0), X(1))
    b.move(Y(1), X(0))
    b.move(Y(3), X(2))
    b.call(3, 16)
    b.is_eq_exact(99, X(0), I(3))

    # Remove w from Y(3) -> verify tag byte_size (16) + v (33) + w_orig (44) + 100 = 193
    b.move(b.A("w"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "find")
    b.get_tuple_element(X(0), 1, Y(1))  # 44
    b.move(b.A("w"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "remove")
    b.move(X(0), Y(3))
    b.bif1(99, "erlang", "map_size", Y(3), X(1))
    b.is_eq_exact(99, X(1), I(2))
    b.move(b.A("v"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "find")
    b.get_tuple_element(X(0), 1, X(3))  # 33
    b.move(b.A("tag"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "find")
    b.get_tuple_element(X(0), 1, X(0))
    b.bif1(99, "erlang", "byte_size", X(0), X(0))  # 16
    b.gc_bif2(99, 4, "erlang", "+", X(3), X(0), X(1))  # 49
    b.gc_bif2(99, 2, "erlang", "+", X(1), Y(1), X(1))  # 93
    b.gc_bif2(99, 2, "erlang", "+", X(1), I(100), X(1))  # 193
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(4)
    b.ret()

    # gcbif_gc/0: invokes keys/1, values/1 via gc_bif1(live=0) and
    # find/2, remove/2, merge/2 via gc_bif2(live=0) with tight heap -> exercises stack-root path
    b.label(69)
    b.func_info("gcbif_gc", 0)
    b.label(70)
    b.allocate(3, 0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [(b.A("a"), I(11)), (b.A("b"), I(22))])
    b.put_map_assoc(0, lit_empty_map, Y(1), 0, [(b.A("b"), I(33)), (b.A("c"), I(44))])
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 62)  # build_big(100, []) fills heap close to 3p cap
    b.move(X(0), Y(2))

    b.gc_bif1(0, 0, "maps", "keys", Y(0), X(0))
    b.move(X(0), X(1))
    b.gc_bif1(0, 0, "maps", "values", Y(0), X(2))
    b.move(X(1), X(0))
    b.move(X(2), X(1))
    b.move(Y(0), X(2))
    b.call(3, 16)
    b.is_eq_exact(99, X(0), I(2))

    b.gc_bif2(0, 0, "maps", "find", b.A("a"), Y(0), X(0))
    b.get_tuple_element(X(0), 1, X(0))
    b.is_eq_exact(99, X(0), I(11))

    b.gc_bif2(0, 0, "maps", "remove", b.A("a"), Y(0), X(0))
    b.bif1(99, "erlang", "map_size", X(0), X(0))
    b.is_eq_exact(99, X(0), I(1))

    b.gc_bif2(0, 0, "maps", "merge", Y(0), Y(1), X(0))
    b.move(X(0), X(1))
    b.move(b.A("b"), X(0))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(33))
    b.put_tuple2(X(0), [b.A("ok"), I(77)])
    b.deallocate(3)
    b.ret()

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w9_maps_extra() -> bytes:
    """Wave 9 fixture: maps:to_list/1, maps:from_list/1, maps:take/2, maps:get/3
    on heap and z=4 literal maps, immutability, duplicate keys (last wins),
    BEAM_MAP_MAX_PAIRS overflow ({system_limit, Trace}), {badarg, Trace} on
    non-list/improper/non-2-tuple, {badmap, M} traces, unknown maps:* cap_denied,
    Cheney GC survival, dynamic arena growth, and gc_bif1/2/3 stack-root safety."""
    b = BeamBuilder("w9_maps_extra")
    b.export("main", 0, 2)
    b.export("badmap_to_list", 0, 22)
    b.export("badmap_take", 0, 26)
    b.export("badmap_get3", 0, 30)
    b.export("badarg_from_list_nonlist", 0, 34)
    b.export("badarg_from_list_improper", 0, 38)
    b.export("badarg_from_list_elem1", 0, 42)
    b.export("badarg_from_list_elem3", 0, 46)
    b.export("badarg_from_list_map_elem", 0, 50)
    b.export("badarg_from_list_ovf_bad", 0, 54)
    b.export("from_list_overflow", 0, 58)
    b.export("from_list_exact_32_dups", 0, 62)
    b.export("maps_unknown", 0, 66)
    b.export("map_grow", 0, 70)
    b.export("gcbif_gc", 0, 74)

    lit_empty_map = b.lit({})
    lit_tuple_key = b.lit((AtomRef("k"), 1))
    lit_const_map = b.lit({
        AtomRef("x"): 11,
        AtomRef("y"): 22,
    })
    lit_dup_list = b.lit([
        ((AtomRef("k"), 1), 5),
        (AtomRef("m"), 6),
        ((AtomRef("k"), 1), 50),
    ])
    lit_16b = b.lit(b"0123456789abcdef")

    # main/0
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(7, 0)

    # M0 = #{a => 10, b => 20, {k, 1} => 30} in Y(0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [
        (b.A("a"), I(10)),
        (b.A("b"), I(20)),
        (lit_tuple_key, I(30)),
    ])

    # 1. maps:to_list/1 on empty literal map -> []
    b.move(lit_empty_map, X(0))
    b.call_ext(1, "maps", "to_list")
    b.is_nil(99, X(0))

    # maps:to_list/1 on heap map M0 matches keys/values order
    b.move(Y(0), X(0))
    b.call_ext(1, "maps", "to_list")
    b.move(X(0), Y(1))
    b.move(Y(0), X(0))
    b.call_ext(1, "maps", "keys")
    b.move(X(0), Y(2))
    b.move(Y(0), X(0))
    b.call_ext(1, "maps", "values")
    b.move(X(0), X(2))
    b.move(Y(1), X(0))
    b.move(Y(2), X(1))
    b.call(3, 16)  # verify_to_list(TL, K, V) == 3
    b.is_eq_exact(99, X(0), I(3))

    # maps:to_list/1 on z=4 literal map matches keys/values order
    b.move(lit_const_map, X(0))
    b.call_ext(1, "maps", "to_list")
    b.move(X(0), Y(2))
    b.move(lit_const_map, X(0))
    b.call_ext(1, "maps", "keys")
    b.move(X(0), Y(3))
    b.move(lit_const_map, X(0))
    b.call_ext(1, "maps", "values")
    b.move(X(0), X(2))
    b.move(Y(2), X(0))
    b.move(Y(3), X(1))
    b.call(3, 16)
    b.is_eq_exact(99, X(0), I(2))

    # 2. maps:from_list/1: [] -> #{}, round-trip from to_list(M0) == M0
    b.move(NIL(), X(0))
    b.call_ext(1, "maps", "from_list")
    b.bif1(99, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(99, X(1), I(0))

    b.move(Y(1), X(0))
    b.call_ext(1, "maps", "from_list")
    b.is_eq_exact(99, X(0), Y(0))

    # maps:from_list/1 on heap list with duplicate keys (last wins: a=>300, b=>200)
    b.test_heap(15, 0)
    b.put_tuple2(X(1), [b.A("a"), I(100)])
    b.put_tuple2(X(2), [b.A("b"), I(200)])
    b.put_tuple2(X(3), [b.A("a"), I(300)])
    b.put_list(X(3), NIL(), X(0))
    b.put_list(X(2), X(0), X(0))
    b.put_list(X(1), X(0), X(0))
    b.call_ext(1, "maps", "from_list")
    b.move(X(0), Y(2))  # M_dup in Y(2)
    b.bif1(99, "erlang", "map_size", Y(2), X(1))
    b.is_eq_exact(99, X(1), I(2))
    b.move(b.A("a"), X(0))
    b.move(Y(2), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(300))

    # maps:from_list/1 on z=4 literal list with duplicate tuple keys (last wins: {k,1}=>50, m=>6)
    b.move(lit_dup_list, X(0))
    b.call_ext(1, "maps", "from_list")
    b.move(X(0), Y(3))  # M_lit_dup in Y(3)
    b.bif1(99, "erlang", "map_size", Y(3), X(1))
    b.is_eq_exact(99, X(1), I(2))
    b.move(lit_tuple_key, X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(50))

    # 3. maps:take/2: miss on heap, literal, and empty maps
    b.move(b.A("missing"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "take")
    b.is_eq_exact(99, X(0), b.A("error"))

    b.move(b.A("nope"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "take")
    b.is_eq_exact(99, X(0), b.A("error"))

    b.move(b.A("a"), X(0))
    b.move(lit_empty_map, X(1))
    b.call_ext(2, "maps", "take")
    b.is_eq_exact(99, X(0), b.A("error"))

    # maps:take/2: hit on heap map (original M0 immutable!)
    b.move(b.A("b"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "take")
    b.is_tuple(99, X(0))
    b.test_arity(99, X(0), 2)
    b.move(X(0), Y(4))  # {20, M1} in Y(4)
    b.get_tuple_element(Y(4), 0, X(1))
    b.get_tuple_element(Y(4), 1, X(2))
    b.is_eq_exact(99, X(1), I(20))
    b.bif1(99, "erlang", "map_size", X(2), X(1))
    b.is_eq_exact(99, X(1), I(2))
    b.move(b.A("b"), X(0))
    b.move(X(2), X(1))
    b.call_ext(2, "maps", "is_key")
    b.is_eq_exact(99, X(0), b.A("false"))
    # M0 untouched
    b.bif1(99, "erlang", "map_size", Y(0), X(1))
    b.is_eq_exact(99, X(1), I(3))
    b.move(b.A("b"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(20))

    # maps:take/2: hit on z=4 literal map (literal immutable!) + take last -> #{}
    b.move(b.A("x"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "take")
    b.get_tuple_element(X(0), 0, Y(5))  # 11
    b.get_tuple_element(X(0), 1, Y(6))  # #{y => 22}
    b.is_eq_exact(99, Y(5), I(11))
    b.move(b.A("x"), X(0))
    b.move(Y(6), X(1))
    b.call_ext(2, "maps", "is_key")
    b.is_eq_exact(99, X(0), b.A("false"))
    b.move(b.A("x"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(11))  # literal untouched
    b.move(b.A("y"), X(0))
    b.move(Y(6), X(1))
    b.call_ext(2, "maps", "take")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(99, X(1), I(22))
    b.bif1(99, "erlang", "map_size", X(2), X(1))
    b.is_eq_exact(99, X(1), I(0))
    b.move(X(2), X(0))
    b.call_ext(1, "maps", "to_list")
    b.is_nil(99, X(0))

    # 4. maps:get/3 on heap, z=4 literal, and empty literal maps
    b.move(b.A("a"), X(0))
    b.move(Y(0), X(1))
    b.move(I(999), X(2))
    b.call_ext(3, "maps", "get")
    b.is_eq_exact(99, X(0), I(10))

    b.move(lit_tuple_key, X(0))
    b.move(Y(0), X(1))
    b.move(I(999), X(2))
    b.call_ext(3, "maps", "get")
    b.is_eq_exact(99, X(0), I(30))

    b.move(b.A("missing"), X(0))
    b.move(Y(0), X(1))
    b.move(I(999), X(2))
    b.call_ext(3, "maps", "get")
    b.is_eq_exact(99, X(0), I(999))

    b.move(b.A("x"), X(0))
    b.move(lit_const_map, X(1))
    b.move(b.A("default"), X(2))
    b.call_ext(3, "maps", "get")
    b.is_eq_exact(99, X(0), I(11))

    b.move(b.A("nope"), X(0))
    b.move(lit_const_map, X(1))
    b.move(b.A("default"), X(2))
    b.call_ext(3, "maps", "get")
    b.is_eq_exact(99, X(0), b.A("default"))

    b.move(b.A("a"), X(0))
    b.move(lit_empty_map, X(1))
    b.move(b.A("empty_def"), X(2))
    b.call_ext(3, "maps", "get")
    b.is_eq_exact(99, X(0), b.A("empty_def"))

    # Run gc_churn(250) with Y(0)..Y(5) live across multiple Cheney GC cycles
    b.move(I(250), X(0))
    b.call(1, 12)

    # Re-verify surviving maps/lists/tuples after GC
    b.move(Y(1), X(0))
    b.call_ext(1, "maps", "from_list")
    b.is_eq_exact(99, X(0), Y(0))

    # Checksum: 10 + 99 + 20 + 11 + 300 + 50 + 200 = 690
    b.move(b.A("a"), X(0))
    b.move(Y(0), X(1))
    b.move(I(0), X(2))
    b.call_ext(3, "maps", "get")
    b.move(X(0), Y(6))  # 10

    b.move(b.A("missing"), X(0))
    b.move(Y(0), X(1))
    b.move(I(99), X(2))
    b.call_ext(3, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 109

    b.get_tuple_element(Y(4), 0, X(0))  # 20
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 129

    b.gc_bif2(99, 0, "erlang", "+", Y(6), Y(5), Y(6))  # 140

    b.move(b.A("a"), X(0))
    b.move(Y(2), X(1))
    b.move(I(0), X(2))
    b.call_ext(3, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 440

    b.move(lit_tuple_key, X(0))
    b.move(Y(3), X(1))
    b.move(I(0), X(2))
    b.call_ext(3, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 490

    b.move(b.A("b"), X(0))
    b.move(Y(2), X(1))
    b.move(I(0), X(2))
    b.call_ext(3, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), X(1))  # 690

    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(7)
    b.ret()

    # gc_churn/1
    b.label(11)
    b.func_info("gc_churn", 1)
    b.label(12)
    b.is_eq_exact(13, X(0), I(0))
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(13)
    b.test_heap(5, 1)
    b.put_tuple2(X(1), [X(0), I(1), I(2), I(3)])
    b.gc_bif2(99, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 12)

    # verify_to_list/3: (ToList, Keys, Vals) -> Count, verifies {K, V} matches Keys/Vals order
    b.label(15)
    b.func_info("verify_to_list", 3)
    b.label(16)
    b.is_nil(17, X(0))
    b.is_nil(99, X(1))
    b.is_nil(99, X(2))
    b.move(I(0), X(0))
    b.ret()
    b.label(17)
    b.allocate(3, 3)
    b.get_list(X(0), X(3), Y(0))  # Pair, PairRest
    b.get_list(X(1), X(4), Y(1))  # K, KRest
    b.get_list(X(2), X(5), Y(2))  # V, VRest
    b.is_tuple(99, X(3))
    b.test_arity(99, X(3), 2)
    b.get_tuple_element(X(3), 0, X(6))
    b.get_tuple_element(X(3), 1, X(7))
    b.is_eq_exact(99, X(6), X(4))
    b.is_eq_exact(99, X(7), X(5))
    b.move(Y(0), X(0))
    b.move(Y(1), X(1))
    b.move(Y(2), X(2))
    b.call(3, 16)
    b.gc_bif2(99, 1, "erlang", "+", X(0), I(1), X(0))
    b.deallocate(3)
    b.ret()

    # Error-trace exports: {badmap, M}
    b.label(21)
    b.func_info("badmap_to_list", 0)
    b.label(22)
    b.move(b.A("bad_tl"), X(0))
    b.call_ext_only(1, "maps", "to_list")

    b.label(25)
    b.func_info("badmap_take", 0)
    b.label(26)
    b.move(b.A("k"), X(0))
    b.move(I(77), X(1))
    b.call_ext_only(2, "maps", "take")

    b.label(29)
    b.func_info("badmap_get3", 0)
    b.label(30)
    b.move(b.A("k"), X(0))
    b.move(b.A("bad_g3"), X(1))
    b.move(I(0), X(2))
    b.call_ext_only(3, "maps", "get")

    # Error-trace exports: {badarg, Trace} for maps:from_list/1
    b.label(33)
    b.func_info("badarg_from_list_nonlist", 0)
    b.label(34)
    b.move(I(42), X(0))
    b.call_ext_only(1, "maps", "from_list")

    b.label(37)
    b.func_info("badarg_from_list_improper", 0)
    b.label(38)
    b.test_heap(5, 0)
    b.put_tuple2(X(1), [b.A("a"), I(1)])
    b.put_list(X(1), b.A("tail"), X(0))
    b.call_ext_only(1, "maps", "from_list")

    b.label(41)
    b.func_info("badarg_from_list_elem1", 0)
    b.label(42)
    b.test_heap(4, 0)
    b.put_tuple2(X(1), [b.A("a")])
    b.put_list(X(1), NIL(), X(0))
    b.call_ext_only(1, "maps", "from_list")

    b.label(45)
    b.func_info("badarg_from_list_elem3", 0)
    b.label(46)
    b.test_heap(6, 0)
    b.put_tuple2(X(1), [b.A("a"), I(1), I(2)])
    b.put_list(X(1), NIL(), X(0))
    b.call_ext_only(1, "maps", "from_list")

    b.label(49)
    b.func_info("badarg_from_list_map_elem", 0)
    b.label(50)
    b.test_heap(2, 0)
    b.put_list(lit_empty_map, NIL(), X(0))
    b.call_ext_only(1, "maps", "from_list")

    # 33 unique pairs followed by invalid element -> {badarg, Trace}
    # Build in reverse: start Acc = [bad], prepend {33,330}..{1,10}
    b.label(53)
    b.func_info("badarg_from_list_ovf_bad", 0)
    b.label(54)
    b.allocate(0, 0)
    b.test_heap(2, 0)
    b.put_list(b.A("bad"), NIL(), X(2))
    b.move(I(33), X(0))
    b.move(I(0), X(1))
    b.call(3, 86)  # build_kv_range(33, 0, [bad]) -> [{1,10},...,{33,330},bad]
    b.deallocate(0)
    b.call_ext_only(1, "maps", "from_list")

    # 33 unique pairs -> {system_limit, Trace}
    b.label(57)
    b.func_info("from_list_overflow", 0)
    b.label(58)
    b.allocate(0, 0)
    b.move(I(33), X(0))
    b.move(I(0), X(1))
    b.move(NIL(), X(2))
    b.call(3, 86)  # build_kv_range(33, 0, []) -> [{1,10},...,{33,330}]
    b.deallocate(0)
    b.call_ext_only(1, "maps", "from_list")

    # 32 unique pairs + 3 duplicate overrides (at tail, so last wins!) -> {ok, 32}
    b.label(61)
    b.func_info("from_list_exact_32_dups", 0)
    b.label(62)
    b.allocate(1, 0)
    b.test_heap(15, 0)
    b.put_tuple2(X(1), [I(1), I(1001)])
    b.put_tuple2(X(3), [I(16), I(1616)])
    b.put_tuple2(X(4), [I(32), I(3232)])
    b.put_list(X(4), NIL(), X(2))
    b.put_list(X(3), X(2), X(2))
    b.put_list(X(1), X(2), X(2))
    b.move(I(32), X(0))
    b.move(I(0), X(1))
    b.call(3, 86)  # [{1,10},...,{32,320},{1,1001},{16,1616},{32,3232}]
    b.call_ext(1, "maps", "from_list")
    b.move(X(0), Y(0))
    b.bif1(99, "erlang", "map_size", Y(0), X(1))
    b.is_eq_exact(99, X(1), I(32))
    b.move(I(1), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(1001))
    b.move(I(16), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(1616))
    b.move(I(32), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(3232))
    b.bif1(99, "erlang", "map_size", Y(0), X(1))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(1)
    b.ret()

    # Unknown maps:* function -> fail closed with cap_denied
    b.label(65)
    b.func_info("maps_unknown", 0)
    b.label(66)
    b.call_ext_only(0, "maps", "unknown_w9")

    # map_grow/0: forces 3p -> 4p dynamic arena growth via build_big(100, [])
    b.label(69)
    b.func_info("map_grow", 0)
    b.label(70)
    b.allocate(4, 0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [(b.A("v"), I(7)), (b.A("tag"), lit_16b)])
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 82)  # build_big(100, []) -> triggers 3p -> 4p
    b.move(X(0), Y(1))

    # Exercise to_list/1 -> from_list/1 across grown arena
    b.move(Y(0), X(0))
    b.call_ext(1, "maps", "to_list")
    b.move(X(0), Y(2))
    b.move(Y(2), X(0))
    b.call_ext(1, "maps", "from_list")
    b.move(X(0), Y(3))
    b.is_eq_exact(99, Y(3), Y(0))

    # Exercise take/2 across grown arena (Y(0) untouched)
    b.move(b.A("v"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "take")
    b.get_tuple_element(X(0), 0, Y(2))  # 7
    b.get_tuple_element(X(0), 1, Y(3))  # #{tag => lit_16b}
    b.is_eq_exact(99, Y(2), I(7))
    b.move(b.A("v"), X(0))
    b.move(Y(0), X(1))
    b.move(I(0), X(2))
    b.call_ext(3, "maps", "get")  # 7 (original untouched)
    b.gc_bif2(99, 1, "erlang", "+", X(0), Y(2), Y(2))  # 14

    b.move(b.A("v"), X(0))
    b.move(Y(3), X(1))
    b.move(I(111), X(2))
    b.call_ext(3, "maps", "get")  # 111 (default after take)
    b.gc_bif2(99, 1, "erlang", "+", X(0), Y(2), Y(2))  # 125

    b.move(b.A("tag"), X(0))
    b.move(Y(3), X(1))
    b.move(I(0), X(2))
    b.call_ext(3, "maps", "get")
    b.bif1(99, "erlang", "byte_size", X(0), X(0))  # 16
    b.gc_bif2(99, 1, "erlang", "+", X(0), Y(2), Y(2))  # 141
    b.gc_bif2(99, 1, "erlang", "+", Y(2), I(100), X(1))  # 241
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(4)
    b.ret()

    # gcbif_gc/0: exercises gc_bif1(live=0) for to_list/from_list,
    # gc_bif2(live=0) for take, gc_bif3(live=0) for get/3 with tight heap
    b.label(73)
    b.func_info("gcbif_gc", 0)
    b.label(74)
    b.allocate(3, 0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [(b.A("a"), I(11)), (b.A("b"), I(22))])
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 82)  # build_big(100, []) fills heap close to 3p cap
    b.move(X(0), Y(2))

    b.gc_bif1(0, 0, "maps", "to_list", Y(0), X(0))
    b.gc_bif1(0, 0, "maps", "from_list", X(0), Y(1))
    b.is_eq_exact(99, Y(1), Y(0))

    b.gc_bif2(0, 0, "maps", "take", b.A("a"), Y(1), X(0))
    b.get_tuple_element(X(0), 0, X(1))  # 11
    b.get_tuple_element(X(0), 1, X(2))  # #{b => 22}
    b.is_eq_exact(99, X(1), I(11))

    b.gc_bif3(0, 0, "maps", "get", b.A("b"), X(2), I(0), X(3))  # 22
    b.gc_bif3(0, 0, "maps", "get", b.A("a"), X(2), I(55), X(4))  # 55
    b.gc_bif2(99, 5, "erlang", "+", X(1), X(3), X(5))  # 33
    b.gc_bif2(99, 6, "erlang", "+", X(5), X(4), X(1))  # 88
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(3)
    b.ret()

    # build_big/2: builds a 100-element list of 4-tuples (> 512 words live)
    b.label(81)
    b.func_info("build_big", 2)
    b.label(82)
    b.is_eq_exact(83, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(83)
    b.test_heap(8, 2)
    b.put_tuple2(X(2), [X(0), I(1), I(2), I(3)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 82)

    # build_kv_range/3: (Cur, Stop, Acc) prepends {Cur, Cur*10} down to Stop+1
    b.label(85)
    b.func_info("build_kv_range", 3)
    b.label(86)
    b.is_eq_exact(87, X(0), X(1))
    b.move(X(2), X(0))
    b.ret()
    b.label(87)
    b.gc_bif2(99, 3, "erlang", "*", X(0), I(10), X(3))
    b.test_heap(5, 4)
    b.put_tuple2(X(4), [X(0), X(3)])
    b.put_list(X(4), X(2), X(2))
    b.gc_bif2(99, 3, "erlang", "-", X(0), I(1), X(0))
    b.call_only(3, 86)

    b.label(99)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w10_maps_lists() -> bytes:
    """Wave 10 fixture: maps:{update/3, with/2, without/2} and
    lists:{reverse/1, reverse/2, member/2, keyfind/3} on heap & z=4 literals,
    immutability, OTP exception traces ({badmap, M}, {badkey, K}, {badarg, Trace}),
    unknown maps:*/lists:* cap_denied, Cheney GC survival, dynamic arena growth,
    and gc_bif1/2/3 live=0 stack-root safety."""
    b = BeamBuilder("w10_maps_lists")
    b.export("main", 0, 2)
    b.export("badmap_update", 0, 12)
    b.export("badkey_update", 0, 16)
    b.export("badmap_with", 0, 20)
    b.export("badmap_without", 0, 24)
    b.export("badarg_with_improper", 0, 28)
    b.export("badarg_with_empty_improper", 0, 32)
    b.export("badarg_with_nonlist", 0, 36)
    b.export("badarg_without_improper", 0, 40)
    b.export("badarg_without_empty_improper", 0, 44)
    b.export("badarg_without_nonlist", 0, 48)
    b.export("badarg_rev1_nonlist", 0, 52)
    b.export("badarg_rev1_improper", 0, 56)
    b.export("badarg_rev2_improper", 0, 60)
    b.export("badarg_member_nonlist", 0, 64)
    b.export("badarg_member_improper", 0, 68)
    b.export("badarg_keyfind_pos0", 0, 72)
    b.export("badarg_keyfind_pos_neg", 0, 76)
    b.export("badarg_keyfind_pos_atom", 0, 80)
    b.export("badarg_keyfind_improper", 0, 84)
    b.export("badarg_keyfind_nonlist", 0, 88)
    b.export("maps_unknown", 0, 92)
    b.export("lists_unknown", 0, 96)
    b.export("grow_test", 0, 100)
    b.export("gcbif_gc", 0, 104)

    lit_empty_map = b.lit({})
    lit_const_map = b.lit({AtomRef("x"): 11, AtomRef("y"): 22})
    lit_keys_y = b.lit([AtomRef("y"), AtomRef("nope")])
    lit_keys_x = b.lit([AtomRef("x"), AtomRef("nope")])
    lit_abc = b.lit([AtomRef("a"), AtomRef("b"), AtomRef("c")])
    lit_tail_de = b.lit([AtomRef("d"), AtomRef("e")])
    lit_kv_list = b.lit([(AtomRef("x"), 42), (AtomRef("y"), 55)])
    lit_10_20_30 = b.lit([10, 20, 30])
    lit_30_20_10 = b.lit([30, 20, 10])
    lit_16b = b.lit(b"0123456789abcdef")

    # main/0
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(7, 0)

    # M0 = #{a => 10, b => 20, c => 30} in Y(0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [
        (b.A("a"), I(10)),
        (b.A("b"), I(20)),
        (b.A("c"), I(30)),
    ])
    b.move(I(0), Y(6))  # accumulator

    # 1. maps:update/3 on heap map (original M0 immutable)
    b.move(b.A("b"), X(0))
    b.move(I(200), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "maps", "update")
    b.move(X(0), Y(1))
    b.bif1(99, "erlang", "map_size", Y(1), X(1))
    b.is_eq_exact(99, X(1), I(3))
    b.move(b.A("b"), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(200))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 200
    b.move(b.A("b"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(20))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 220

    # maps:update/3 on z=4 literal map (literal untouched)
    b.move(b.A("x"), X(0))
    b.move(I(99), X(1))
    b.move(lit_const_map, X(2))
    b.call_ext(3, "maps", "update")
    b.move(X(0), X(2))
    b.move(b.A("x"), X(0))
    b.move(X(2), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(99))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 319
    b.move(b.A("x"), X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(11))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 330

    # 2. maps:with/2 on heap map with duplicates + missing key
    b.test_heap(8, 0)
    b.put_list(b.A("missing"), NIL(), X(0))
    b.put_list(b.A("a"), X(0), X(0))
    b.put_list(b.A("c"), X(0), X(0))
    b.put_list(b.A("a"), X(0), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "with")
    b.move(X(0), Y(2))
    b.bif1(99, "erlang", "map_size", Y(2), X(1))
    b.is_eq_exact(99, X(1), I(2))
    b.move(b.A("b"), X(0))
    b.move(Y(2), X(1))
    b.call_ext(2, "maps", "is_key")
    b.is_eq_exact(99, X(0), b.A("false"))
    b.move(b.A("a"), X(0))
    b.move(Y(2), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 340
    b.move(b.A("c"), X(0))
    b.move(Y(2), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 370
    b.bif1(99, "erlang", "map_size", Y(0), X(1))
    b.is_eq_exact(99, X(1), I(3))

    # maps:with/2 on z=4 literal map & literal key list
    b.move(lit_keys_y, X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "with")
    b.move(X(0), X(2))
    b.bif1(99, "erlang", "map_size", X(2), X(1))
    b.is_eq_exact(99, X(1), I(1))
    b.move(b.A("y"), X(0))
    b.move(X(2), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 392

    # maps:with/2 empty key list, empty map, all-keys match
    b.move(NIL(), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "with")
    b.bif1(99, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(99, X(1), I(0))
    b.move(lit_keys_y, X(0))
    b.move(lit_empty_map, X(1))
    b.call_ext(2, "maps", "with")
    b.bif1(99, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(99, X(1), I(0))
    b.test_heap(6, 0)
    b.put_list(b.A("c"), NIL(), X(0))
    b.put_list(b.A("b"), X(0), X(0))
    b.put_list(b.A("a"), X(0), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "with")
    b.is_eq_exact(99, X(0), Y(0))

    # 3. maps:without/2 on heap map with duplicates + missing key
    b.test_heap(6, 0)
    b.put_list(b.A("missing"), NIL(), X(0))
    b.put_list(b.A("b"), X(0), X(0))
    b.put_list(b.A("b"), X(0), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "without")
    b.move(X(0), Y(3))
    b.is_eq_exact(99, Y(3), Y(2))
    b.move(b.A("a"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 402
    b.move(b.A("c"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 432

    # maps:without/2 on z=4 literal map & literal key list
    b.move(lit_keys_x, X(0))
    b.move(lit_const_map, X(1))
    b.call_ext(2, "maps", "without")
    b.move(X(0), X(2))
    b.bif1(99, "erlang", "map_size", X(2), X(1))
    b.is_eq_exact(99, X(1), I(1))
    b.move(b.A("y"), X(0))
    b.move(X(2), X(1))
    b.call_ext(2, "maps", "get")
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # 454
    b.bif1(99, "erlang", "map_size", lit_const_map, X(1))
    b.is_eq_exact(99, X(1), I(2))

    # maps:without/2 empty keys, no-match keys, all keys removed, empty map
    b.move(NIL(), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "without")
    b.is_eq_exact(99, X(0), Y(0))
    b.test_heap(2, 0)
    b.put_list(b.A("zzz"), NIL(), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "without")
    b.is_eq_exact(99, X(0), Y(0))
    b.test_heap(6, 0)
    b.put_list(b.A("c"), NIL(), X(0))
    b.put_list(b.A("b"), X(0), X(0))
    b.put_list(b.A("a"), X(0), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "without")
    b.bif1(99, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(99, X(1), I(0))
    b.move(lit_keys_x, X(0))
    b.move(lit_empty_map, X(1))
    b.call_ext(2, "maps", "without")
    b.bif1(99, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(99, X(1), I(0))

    # 4. lists:reverse/1 & lists:reverse/2
    b.move(NIL(), X(0))
    b.call_ext(1, "lists", "reverse")
    b.is_nil(99, X(0))

    b.test_heap(2, 0)
    b.put_list(I(7), NIL(), X(0))
    b.move(X(0), Y(4))
    b.call_ext(1, "lists", "reverse")
    b.is_eq_exact(99, X(0), Y(4))

    b.test_heap(6, 0)
    b.put_list(I(30), NIL(), X(0))
    b.put_list(I(20), X(0), X(0))
    b.put_list(I(10), X(0), X(0))
    b.move(X(0), Y(5))
    b.call_ext(1, "lists", "reverse")
    b.move(X(0), Y(4))
    b.is_eq_exact(99, Y(4), lit_30_20_10)
    b.is_eq_exact(99, Y(5), lit_10_20_30)  # original untouched

    b.get_list(Y(4), X(0), X(1))
    b.gc_bif2(99, 2, "erlang", "+", Y(6), X(0), Y(6))  # +30 = 484
    b.get_list(X(1), X(0), X(1))
    b.gc_bif2(99, 2, "erlang", "+", Y(6), X(0), Y(6))  # +20 = 504
    b.get_list(X(1), X(0), X(1))
    b.is_nil(99, X(1))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(0), Y(6))  # +10 = 514

    # lists:reverse/1 on z=4 literal list
    b.move(lit_abc, X(0))
    b.call_ext(1, "lists", "reverse")
    b.get_list(X(0), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("c"))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("b"))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("a"))
    b.is_nil(99, X(2))

    # lists:reverse/2: empty + list, empty + non-list tail, proper, improper tail, literals
    b.move(NIL(), X(0))
    b.move(lit_tail_de, X(1))
    b.call_ext(2, "lists", "reverse")
    b.is_eq_exact(99, X(0), lit_tail_de)

    b.move(NIL(), X(0))
    b.move(b.A("foo"), X(1))
    b.call_ext(2, "lists", "reverse")
    b.is_eq_exact(99, X(0), b.A("foo"))

    b.test_heap(4, 0)
    b.put_list(I(20), NIL(), X(0))
    b.put_list(I(10), X(0), X(0))
    b.move(I(99), X(1))
    b.call_ext(2, "lists", "reverse")  # [20, 10 | 99]
    b.get_list(X(0), X(1), X(2))
    b.is_eq_exact(99, X(1), I(20))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), I(10))
    b.is_eq_exact(99, X(2), I(99))
    b.gc_bif2(99, 3, "erlang", "+", Y(6), X(2), Y(6))  # +99 = 613

    b.move(lit_abc, X(0))
    b.move(lit_tail_de, X(1))
    b.call_ext(2, "lists", "reverse")  # [c, b, a, d, e]
    b.get_list(X(0), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("c"))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("b"))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("a"))
    b.is_eq_exact(99, X(2), lit_tail_de)

    # 5. lists:member/2
    b.move(b.A("a"), X(0))
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "member")
    b.is_eq_exact(99, X(0), b.A("false"))

    b.move(I(20), X(0))
    b.move(Y(5), X(1))
    b.call_ext(2, "lists", "member")
    b.is_eq_exact(99, X(0), b.A("true"))

    b.move(I(99), X(0))
    b.move(Y(5), X(1))
    b.call_ext(2, "lists", "member")
    b.is_eq_exact(99, X(0), b.A("false"))

    b.move(b.A("b"), X(0))
    b.move(lit_abc, X(1))
    b.call_ext(2, "lists", "member")
    b.is_eq_exact(99, X(0), b.A("true"))

    b.move(b.A("z"), X(0))
    b.move(lit_abc, X(1))
    b.call_ext(2, "lists", "member")
    b.is_eq_exact(99, X(0), b.A("false"))

    # Deep structural match with map element
    b.test_heap(4, 0)
    b.put_list(lit_const_map, NIL(), X(1))
    b.put_list(b.A("a"), X(1), X(1))
    b.move(lit_const_map, X(0))
    b.call_ext(2, "lists", "member")
    b.is_eq_exact(99, X(0), b.A("true"))

    # Early match before improper tail -> true
    b.test_heap(2, 0)
    b.put_list(b.A("a"), b.A("bad_tail"), X(1))
    b.move(b.A("a"), X(0))
    b.call_ext(2, "lists", "member")
    b.is_eq_exact(99, X(0), b.A("true"))

    # 6. lists:keyfind/3
    b.move(b.A("k"), X(0))
    b.move(I(1), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "lists", "keyfind")
    b.is_eq_exact(99, X(0), b.A("false"))

    # Build [not_tup, {a}, {b, 20, 200}, {b, 999}]
    b.test_heap(17, 0)
    b.put_tuple2(X(3), [b.A("b"), I(999)])
    b.put_list(X(3), NIL(), X(2))
    b.put_tuple2(X(3), [b.A("b"), I(20), I(200)])
    b.put_list(X(3), X(2), X(2))
    b.put_tuple2(X(3), [b.A("a")])
    b.put_list(X(3), X(2), X(2))
    b.put_list(b.A("not_tup"), X(2), X(2))
    b.move(b.A("b"), X(0))
    b.move(I(1), X(1))
    b.call_ext(3, "lists", "keyfind")
    b.get_tuple_element(X(0), 2, X(1))
    b.is_eq_exact(99, X(1), I(200))
    b.gc_bif2(99, 2, "erlang", "+", Y(6), X(1), Y(6))  # +200 = 813

    # Skip map & short tuple when searching Pos=3
    b.test_heap(13, 0)
    b.put_tuple2(X(3), [b.A("b"), I(20), I(200)])
    b.put_list(X(3), NIL(), X(2))
    b.put_tuple2(X(3), [b.A("a"), I(1)])
    b.put_list(X(3), X(2), X(2))
    b.put_list(lit_const_map, X(2), X(2))
    b.move(I(200), X(0))
    b.move(I(3), X(1))
    b.call_ext(3, "lists", "keyfind")
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(99, X(1), b.A("b"))

    # z=4 literal list: miss, Pos > arity, hit
    b.move(b.A("z"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.call_ext(3, "lists", "keyfind")
    b.is_eq_exact(99, X(0), b.A("false"))

    b.move(b.A("x"), X(0))
    b.move(I(5), X(1))
    b.move(lit_kv_list, X(2))
    b.call_ext(3, "lists", "keyfind")
    b.is_eq_exact(99, X(0), b.A("false"))

    b.move(b.A("x"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.call_ext(3, "lists", "keyfind")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(42))
    b.gc_bif2(99, 2, "erlang", "+", Y(6), X(1), Y(6))  # +42 = 855

    # Early match before improper tail -> {a, 77}
    b.test_heap(5, 0)
    b.put_tuple2(X(3), [b.A("a"), I(77)])
    b.put_list(X(3), b.A("bad_tail"), X(2))
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.call_ext(3, "lists", "keyfind")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(77))
    b.gc_bif2(99, 2, "erlang", "+", Y(6), X(1), Y(6))  # +77 = 932

    # 7. Force multiple Cheney GC cycles & verify live structures survived
    b.move(I(40), X(0))
    b.move(NIL(), X(1))
    b.call(2, 108)  # gc_burn(40, [])
    b.move(b.A("b"), X(0))
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(200))
    b.bif1(99, "erlang", "map_size", Y(2), X(1))
    b.is_eq_exact(99, X(1), I(2))
    b.is_eq_exact(99, Y(3), Y(2))
    b.is_eq_exact(99, Y(4), lit_30_20_10)
    b.is_eq_exact(99, Y(5), lit_10_20_30)
    b.is_eq_exact(99, Y(6), I(932))

    b.put_tuple2(X(0), [b.A("ok"), Y(6)])
    b.deallocate(7)
    b.ret()

    # Negative / trace exports
    def emit_bad(lbl_fi: int, lbl: int, name: str, setup_fn) -> None:
        b.label(lbl_fi)
        b.func_info(name, 0)
        b.label(lbl)
        setup_fn()

    emit_bad(11, 12, "badmap_update", lambda: (
        b.move(b.A("a"), X(0)),
        b.move(I(1), X(1)),
        b.move(b.A("bad_u"), X(2)),
        b.call_ext_only(3, "maps", "update"),
    ))
    emit_bad(15, 16, "badkey_update", lambda: (
        b.move(b.A("missing_u"), X(0)),
        b.move(I(1), X(1)),
        b.move(lit_const_map, X(2)),
        b.call_ext_only(3, "maps", "update"),
    ))
    emit_bad(19, 20, "badmap_with", lambda: (
        b.move(NIL(), X(0)),
        b.move(b.A("bad_w"), X(1)),
        b.call_ext_only(2, "maps", "with"),
    ))
    emit_bad(23, 24, "badmap_without", lambda: (
        b.move(NIL(), X(0)),
        b.move(b.A("bad_wo"), X(1)),
        b.call_ext_only(2, "maps", "without"),
    ))
    emit_bad(27, 28, "badarg_with_improper", lambda: (
        b.test_heap(2, 0),
        b.put_list(b.A("x"), b.A("bad"), X(0)),
        b.move(lit_const_map, X(1)),
        b.call_ext_only(2, "maps", "with"),
    ))
    emit_bad(31, 32, "badarg_with_empty_improper", lambda: (
        b.test_heap(2, 0),
        b.put_list(b.A("x"), b.A("bad"), X(0)),
        b.move(lit_empty_map, X(1)),
        b.call_ext_only(2, "maps", "with"),
    ))
    emit_bad(35, 36, "badarg_with_nonlist", lambda: (
        b.move(I(42), X(0)),
        b.move(lit_const_map, X(1)),
        b.call_ext_only(2, "maps", "with"),
    ))
    emit_bad(39, 40, "badarg_without_improper", lambda: (
        b.test_heap(2, 0),
        b.put_list(b.A("x"), b.A("bad"), X(0)),
        b.move(lit_const_map, X(1)),
        b.call_ext_only(2, "maps", "without"),
    ))
    emit_bad(43, 44, "badarg_without_empty_improper", lambda: (
        b.test_heap(2, 0),
        b.put_list(b.A("x"), b.A("bad"), X(0)),
        b.move(lit_empty_map, X(1)),
        b.call_ext_only(2, "maps", "without"),
    ))
    emit_bad(47, 48, "badarg_without_nonlist", lambda: (
        b.move(b.A("not_list"), X(0)),
        b.move(lit_const_map, X(1)),
        b.call_ext_only(2, "maps", "without"),
    ))
    emit_bad(51, 52, "badarg_rev1_nonlist", lambda: (
        b.move(I(99), X(0)),
        b.call_ext_only(1, "lists", "reverse"),
    ))
    emit_bad(55, 56, "badarg_rev1_improper", lambda: (
        b.test_heap(2, 0),
        b.put_list(I(1), I(2), X(0)),
        b.call_ext_only(1, "lists", "reverse"),
    ))
    emit_bad(59, 60, "badarg_rev2_improper", lambda: (
        b.test_heap(2, 0),
        b.put_list(I(1), I(2), X(0)),
        b.move(NIL(), X(1)),
        b.call_ext_only(2, "lists", "reverse"),
    ))
    emit_bad(63, 64, "badarg_member_nonlist", lambda: (
        b.move(b.A("a"), X(0)),
        b.move(I(123), X(1)),
        b.call_ext_only(2, "lists", "member"),
    ))
    emit_bad(67, 68, "badarg_member_improper", lambda: (
        b.test_heap(2, 0),
        b.put_list(b.A("a"), b.A("bad"), X(1)),
        b.move(b.A("missing"), X(0)),
        b.call_ext_only(2, "lists", "member"),
    ))
    emit_bad(71, 72, "badarg_keyfind_pos0", lambda: (
        b.move(b.A("a"), X(0)),
        b.move(I(0), X(1)),
        b.move(NIL(), X(2)),
        b.call_ext_only(3, "lists", "keyfind"),
    ))
    emit_bad(75, 76, "badarg_keyfind_pos_neg", lambda: (
        b.move(b.A("a"), X(0)),
        b.move(I(-1), X(1)),
        b.move(NIL(), X(2)),
        b.call_ext_only(3, "lists", "keyfind"),
    ))
    emit_bad(79, 80, "badarg_keyfind_pos_atom", lambda: (
        b.move(b.A("a"), X(0)),
        b.move(b.A("one"), X(1)),
        b.move(NIL(), X(2)),
        b.call_ext_only(3, "lists", "keyfind"),
    ))
    emit_bad(83, 84, "badarg_keyfind_improper", lambda: (
        b.test_heap(5, 0),
        b.put_tuple2(X(3), [b.A("a"), I(1)]),
        b.put_list(X(3), b.A("bad"), X(2)),
        b.move(b.A("missing"), X(0)),
        b.move(I(1), X(1)),
        b.call_ext_only(3, "lists", "keyfind"),
    ))
    emit_bad(87, 88, "badarg_keyfind_nonlist", lambda: (
        b.move(b.A("a"), X(0)),
        b.move(I(1), X(1)),
        b.move(I(7), X(2)),
        b.call_ext_only(3, "lists", "keyfind"),
    ))
    emit_bad(91, 92, "maps_unknown", lambda: (
        b.call_ext_only(0, "maps", "unknown_w10"),
    ))
    emit_bad(95, 96, "lists_unknown", lambda: (
        b.call_ext_only(0, "lists", "unknown_w10"),
    ))

    # grow_test/0: fills heap past 3p cap via build_big(100, []), then runs
    # maps:{update,with,without} & lists:{reverse/1,reverse/2}
    b.label(99)
    b.badmatch(X(0))

    b.label(101)
    b.func_info("grow_test", 0)
    b.label(100)
    b.allocate(4, 0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [
        (b.A("tag"), lit_16b),
        (b.A("a"), I(10)),
        (b.A("b"), I(20)),
    ])
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 112)  # build_big(100, []) -> forces 3p -> 4p growth
    b.move(X(0), Y(1))

    b.move(b.A("a"), X(0))
    b.move(I(111), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "maps", "update")
    b.move(X(0), Y(2))

    # original Y(0) untouched
    b.move(b.A("a"), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(10))

    # with / without across grown arena
    b.test_heap(2, 0)
    b.move(lit_keys_x, X(0))
    b.put_list(b.A("a"), X(0), X(0))
    b.move(Y(2), X(1))
    b.call_ext(2, "maps", "with")
    b.move(X(0), Y(3))
    b.move(b.A("a"), X(0))
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(111))

    b.test_heap(2, 0)
    b.put_list(b.A("b"), NIL(), X(0))
    b.move(Y(2), X(1))
    b.call_ext(2, "maps", "without")
    b.bif1(99, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(99, X(1), I(2))

    # lists:reverse/1 & /2 on grown arena
    b.move(lit_10_20_30, X(0))
    b.call_ext(1, "lists", "reverse")
    b.is_eq_exact(99, X(0), lit_30_20_10)

    b.move(lit_abc, X(0))
    b.move(lit_tail_de, X(1))
    b.call_ext(2, "lists", "reverse")
    b.get_list(X(0), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("c"))

    b.put_tuple2(X(0), [b.A("ok"), I(111)])
    b.deallocate(4)
    b.ret()

    # gcbif_gc/0: exercises gc_bif1/2/3 with live=0 and tight heap
    b.label(103)
    b.func_info("gcbif_gc", 0)
    b.label(104)
    b.allocate(3, 0)
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [(b.A("a"), I(11)), (b.A("b"), I(22))])
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 112)
    b.move(X(0), Y(2))

    b.gc_bif3(0, 0, "maps", "update", b.A("a"), I(50), Y(0), Y(1))
    b.gc_bif2(0, 0, "maps", "with", lit_keys_x, Y(1), X(0))
    b.bif1(99, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(99, X(1), I(0))
    b.test_heap(2, 0)
    b.put_list(b.A("a"), NIL(), X(0))
    b.gc_bif2(0, 0, "maps", "without", X(0), Y(1), X(1))
    b.move(b.A("b"), X(0))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(99, X(0), I(22))

    b.gc_bif1(0, 0, "lists", "reverse", lit_10_20_30, X(1))
    b.is_eq_exact(99, X(1), lit_30_20_10)
    b.gc_bif2(0, 0, "lists", "reverse", lit_abc, lit_tail_de, X(1))
    b.get_list(X(1), X(2), X(3))
    b.is_eq_exact(99, X(2), b.A("c"))

    b.put_tuple2(X(0), [b.A("ok"), I(72)])
    b.deallocate(3)
    b.ret()

    # gc_burn/2: allocates disposable 6-tuples across multiple GC cycles
    b.label(107)
    b.func_info("gc_burn", 2)
    b.label(108)
    b.is_eq_exact(109, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(109)
    b.test_heap(9, 2)
    b.put_tuple2(X(2), [X(0), I(1), I(2), I(3), I(4), I(5)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 108)

    # build_big/2: builds a 100-element list of 4-tuples (> 512 words live)
    b.label(111)
    b.func_info("build_big", 2)
    b.label(112)
    b.is_eq_exact(113, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(113)
    b.test_heap(8, 2)
    b.put_tuple2(X(2), [X(0), I(1), I(2), I(3)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 112)

    b.int_code_end()
    return b.build()


def build_w11_lists_extra() -> bytes:
    """Wave 11: lists:{keymember/3, keyreplace/4, keystore/4, append/2, flatten/1}."""
    b = BeamBuilder("w11_lists_extra")
    b.export("main", 0, 2)
    b.export("badarg_keymember_pos0", 0, 12)
    b.export("badarg_keymember_pos_neg", 0, 16)
    b.export("badarg_keymember_pos_atom", 0, 20)
    b.export("badarg_keymember_nonlist", 0, 24)
    b.export("badarg_keymember_improper", 0, 28)
    b.export("badarg_keyreplace_pos0", 0, 32)
    b.export("badarg_keyreplace_pos_neg", 0, 36)
    b.export("badarg_keyreplace_pos_atom", 0, 40)
    b.export("badarg_keyreplace_nontuple", 0, 44)
    b.export("badarg_keyreplace_nonlist", 0, 48)
    b.export("badarg_keyreplace_improper", 0, 52)
    b.export("badarg_keyreplace_imp_after", 0, 56)
    b.export("badarg_keystore_pos0", 0, 60)
    b.export("badarg_keystore_pos_neg", 0, 64)
    b.export("badarg_keystore_pos_atom", 0, 68)
    b.export("badarg_keystore_nontuple", 0, 72)
    b.export("badarg_keystore_nonlist", 0, 76)
    b.export("badarg_keystore_improper", 0, 80)
    b.export("badarg_keystore_imp_after", 0, 84)
    b.export("badarg_append_nonlist", 0, 88)
    b.export("badarg_append_improper", 0, 92)
    b.export("badarg_flatten_nonlist", 0, 96)
    b.export("badarg_flatten_improper_top", 0, 100)
    b.export("badarg_flatten_improper_nested", 0, 104)
    b.export("flatten_depth_ok", 0, 108)
    b.export("badarg_flatten_depth_overflow", 0, 112)
    b.export("flatten_exp_dag", 0, 116)
    b.export("flatten_arg", 1, 120)
    b.export("lists_unknown", 0, 124)
    b.export("grow_test", 0, 128)

    lit_kv_list = b.lit([
        AtomRef("skip"),
        (),
        (AtomRef("a"), 10),
        (AtomRef("a"), 30),
    ])
    lit_tuple_key = b.lit((AtomRef("k"), 1))
    lit_app_left = b.lit([1, 2, 3])
    lit_app_right = b.lit([4, 5])
    lit_app_expect = b.lit([1, 2, 3, 4, 5])
    lit_nested = b.lit([[], [1, [2, []]], 3, [[4]], [[]]])
    lit_mixed_leaves = b.lit([
        (AtomRef("t"), [1, 2]),
        [{AtomRef("m"): [3]}],
        b"hi",
        AtomRef("ok"),
    ])
    lit_new_a = b.lit((AtomRef("a"), 99))
    lit_new_a2 = b.lit((AtomRef("a"), 55))
    lit_new_z = b.lit((AtomRef("z"), 77))
    lit_empty_tup = b.lit(())
    lit_12_34 = b.lit([1, 2, 3, 4])
    lit_shared_expect = b.lit([7, 8, 7, 8])

    # main/0
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(7, 0)
    b.move(I(0), Y(6))  # accumulator

    # Build heap tuple list L0 = [skip, {}, {{k,1}, 10}, {b, 20}, {{k,1}, 30}] in Y(0)
    b.test_heap(22, 0)
    b.put_tuple2(X(1), [lit_tuple_key, I(10)])
    b.put_tuple2(X(2), [b.A("b"), I(20)])
    b.put_tuple2(X(3), [lit_tuple_key, I(30)])
    b.put_list(X(3), NIL(), X(0))
    b.put_list(X(2), X(0), X(0))
    b.put_list(X(1), X(0), X(0))
    b.put_list(lit_empty_tup, X(0), X(0))
    b.put_list(b.A("skip"), X(0), Y(0))

    # 1. lists:keymember/3 on heap and z=4 literal lists
    b.move(lit_tuple_key, X(0))
    b.move(I(1), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "lists", "keymember")
    b.is_eq_exact(99, X(0), b.A("true"))

    b.move(I(20), X(0))
    b.move(I(2), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "lists", "keymember")
    b.is_eq_exact(99, X(0), b.A("true"))

    b.move(b.A("missing"), X(0))
    b.move(I(1), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "lists", "keymember")
    b.is_eq_exact(99, X(0), b.A("false"))

    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.call_ext(3, "lists", "keymember")
    b.is_eq_exact(99, X(0), b.A("true"))

    b.move(b.A("z"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.call_ext(3, "lists", "keymember")
    b.is_eq_exact(99, X(0), b.A("false"))

    # Add 1 for keymember pass
    b.gc_bif2(99, 0, "erlang", "+", Y(6), I(1), Y(6))  # 1

    # 2. lists:keyreplace/4 on z=4 literal (first match only, literal untouched)
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.move(lit_new_a, X(3))
    b.call_ext(4, "lists", "keyreplace")
    b.move(X(0), Y(1))
    # Verify exact list [skip, {}, {a, 99}, {a, 30}]
    b.get_list(Y(1), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("skip"))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), lit_empty_tup)
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), lit_new_a)
    b.get_list(X(2), X(1), X(2))
    b.get_tuple_element(X(1), 0, X(3))
    b.get_tuple_element(X(1), 1, X(4))
    b.is_eq_exact(99, X(3), b.A("a"))
    b.is_eq_exact(99, X(4), I(30))
    b.is_nil(99, X(2))
    # Verify original literal untouched: keyfind(a, 1, lit_kv_list) -> {a, 10}
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.call_ext(3, "lists", "keyfind")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(10))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(1), Y(6))  # 11

    # Verify replacement has {a, 99}
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(Y(1), X(2))
    b.call_ext(3, "lists", "keyfind")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(99))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(1), Y(6))  # 110

    # keyreplace with 0-tuple NewTuple -> [skip, {}, {}, {a, 30}]
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.move(lit_empty_tup, X(3))
    b.call_ext(4, "lists", "keyreplace")
    b.get_list(X(0), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("skip"))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), lit_empty_tup)
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), lit_empty_tup)
    b.get_list(X(2), X(1), X(2))
    b.get_tuple_element(X(1), 1, X(3))
    b.is_eq_exact(99, X(3), I(30))
    b.is_nil(99, X(2))

    # keyreplace absent returns original list unchanged (both heap and [])
    b.move(b.A("nope"), X(0))
    b.move(I(1), X(1))
    b.move(Y(0), X(2))
    b.move(lit_new_z, X(3))
    b.call_ext(4, "lists", "keyreplace")
    b.is_eq_exact(99, X(0), Y(0))

    b.move(b.A("nope"), X(0))
    b.move(I(1), X(1))
    b.move(NIL(), X(2))
    b.move(lit_new_z, X(3))
    b.call_ext(4, "lists", "keyreplace")
    b.is_nil(99, X(0))

    # keyreplace on heap list (tuple key match at pos 1, original untouched)
    b.move(lit_tuple_key, X(0))
    b.move(I(1), X(1))
    b.move(Y(0), X(2))
    b.move(lit_new_a2, X(3))
    b.call_ext(4, "lists", "keyreplace")
    b.move(X(0), Y(2))
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(Y(2), X(2))
    b.call_ext(3, "lists", "keyfind")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(55))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(1), Y(6))  # 165
    # Verify original Y(0) still has {{k,1}, 10}
    b.move(lit_tuple_key, X(0))
    b.move(I(1), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "lists", "keyfind")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(10))

    # 3. lists:keystore/4 replace first match on z=4 literal
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.move(lit_new_a, X(3))
    b.call_ext(4, "lists", "keystore")
    b.is_eq_exact(99, X(0), Y(1))

    # keystore append when absent on z=4 literal (literal untouched)
    b.move(b.A("z"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.move(lit_new_z, X(3))
    b.call_ext(4, "lists", "keystore")
    b.move(X(0), Y(3))
    # Verify exact list [skip, {}, {a, 10}, {a, 30}, {z, 77}]
    b.get_list(Y(3), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("skip"))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), lit_empty_tup)
    b.get_list(X(2), X(1), X(2))
    b.get_tuple_element(X(1), 1, X(3))
    b.is_eq_exact(99, X(3), I(10))
    b.get_list(X(2), X(1), X(2))
    b.get_tuple_element(X(1), 1, X(3))
    b.is_eq_exact(99, X(3), I(30))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), lit_new_z)
    b.is_nil(99, X(2))
    b.move(b.A("z"), X(0))
    b.move(I(1), X(1))
    b.move(lit_kv_list, X(2))
    b.call_ext(3, "lists", "keymember")
    b.is_eq_exact(99, X(0), b.A("false"))
    b.move(b.A("z"), X(0))
    b.move(I(1), X(1))
    b.move(Y(3), X(2))
    b.call_ext(3, "lists", "keyfind")
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(99, X(1), I(77))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(1), Y(6))  # 242

    # keystore on empty list [] -> [NewTuple]
    b.move(b.A("z"), X(0))
    b.move(I(1), X(1))
    b.move(NIL(), X(2))
    b.move(lit_new_z, X(3))
    b.call_ext(4, "lists", "keystore")
    b.get_list(X(0), X(1), X(2))
    b.is_eq_exact(99, X(1), lit_new_z)
    b.is_nil(99, X(2))

    # 4. lists:append/2 on literal & heap lists + arbitrary right tail
    b.move(lit_app_left, X(0))
    b.move(lit_app_right, X(1))
    b.call_ext(2, "lists", "append")
    b.move(X(0), Y(4))
    b.is_eq_exact(99, Y(4), lit_app_expect)

    # append([], tail) returns exact tail
    b.move(NIL(), X(0))
    b.move(b.A("tail_atom"), X(1))
    b.call_ext(2, "lists", "append")
    b.is_eq_exact(99, X(0), b.A("tail_atom"))

    # append([1, 2], 99) -> [1, 2 | 99] (improper tail allowed)
    b.test_heap(4, 0)
    b.put_list(I(2), NIL(), X(0))
    b.put_list(I(1), X(0), X(0))
    b.move(I(99), X(1))
    b.call_ext(2, "lists", "append")
    b.get_list(X(0), X(1), X(2))
    b.is_eq_exact(99, X(1), I(1))
    b.get_list(X(2), X(3), X(4))
    b.is_eq_exact(99, X(3), I(2))
    b.is_eq_exact(99, X(4), I(99))
    b.gc_bif2(99, 1, "erlang", "+", Y(6), X(4), Y(6))  # 341

    # 5. lists:flatten/1 on [], [[], [[]]], nested literal, mixed leaves, shared DAG
    b.move(NIL(), X(0))
    b.call_ext(1, "lists", "flatten")
    b.is_nil(99, X(0))

    # [[], [[]]] built on heap -> []
    b.test_heap(6, 0)
    b.put_list(NIL(), NIL(), X(1))
    b.put_list(X(1), NIL(), X(0))
    b.put_list(NIL(), X(0), X(0))
    b.call_ext(1, "lists", "flatten")
    b.is_nil(99, X(0))

    b.move(lit_nested, X(0))
    b.call_ext(1, "lists", "flatten")
    b.move(X(0), Y(5))
    b.is_eq_exact(99, Y(5), lit_12_34)

    # Mixed leaves: [{t, [1, 2]}, [#{m => [3]}], <<"hi">>, ok] -> [{t, [1, 2]}, #{m => [3]}, <<"hi">>, ok]
    b.move(lit_mixed_leaves, X(0))
    b.call_ext(1, "lists", "flatten")
    b.get_list(X(0), X(1), X(2))
    b.is_tuple(99, X(1))
    b.get_tuple_element(X(1), 0, X(3))
    b.is_eq_exact(99, X(3), b.A("t"))
    b.get_list(X(2), X(1), X(2))
    b.is_map(99, X(1))
    b.bif1(99, "erlang", "map_size", X(1), X(3))
    b.is_eq_exact(99, X(3), I(1))
    b.get_list(X(2), X(1), X(2))
    b.bif1(99, "erlang", "byte_size", X(1), X(3))
    b.is_eq_exact(99, X(3), I(2))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), b.A("ok"))
    b.is_nil(99, X(2))

    # Shared DAG: S = [7, 8], L = [S, S] -> [7, 8, 7, 8]
    b.test_heap(8, 0)
    b.put_list(I(8), NIL(), X(1))
    b.put_list(I(7), X(1), X(1))
    b.put_list(X(1), NIL(), X(0))
    b.put_list(X(1), X(0), X(0))
    b.call_ext(1, "lists", "flatten")
    b.is_eq_exact(99, X(0), lit_shared_expect)

    # Heap nested list + sum elements: 1 + 2 + 3 + 4 = 10 -> 351
    b.test_heap(14, 0)
    b.put_list(I(4), NIL(), X(1))
    b.put_list(I(3), NIL(), X(2))
    b.put_list(X(2), X(1), X(1))
    b.put_list(I(2), NIL(), X(3))
    b.put_list(X(3), X(1), X(1))
    b.put_list(I(1), X(1), X(0))
    b.call_ext(1, "lists", "flatten")
    b.is_eq_exact(99, X(0), lit_12_34)
    b.get_list(X(0), X(1), X(0))
    b.gc_bif2(99, 2, "erlang", "+", Y(6), X(1), Y(6))  # 342
    b.get_list(X(0), X(1), X(0))
    b.gc_bif2(99, 2, "erlang", "+", Y(6), X(1), Y(6))  # 344
    b.get_list(X(0), X(1), X(0))
    b.gc_bif2(99, 2, "erlang", "+", Y(6), X(1), Y(6))  # 347
    b.get_list(X(0), X(1), X(0))
    b.gc_bif2(99, 2, "erlang", "+", Y(6), X(1), Y(6))  # 351
    b.is_nil(99, X(0))

    # Run gc_churn(250) with Y(0)..Y(5) live across Cheney GC cycles
    b.move(I(250), X(0))
    b.call(1, 6)

    # Re-verify surviving lists after GC
    b.move(Y(1), X(0))
    b.get_list(X(0), X(1), X(2))
    b.get_list(X(2), X(1), X(2))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), lit_new_a)
    b.move(Y(3), X(0))
    b.move(b.A("z"), X(0))
    b.move(I(1), X(1))
    b.move(Y(3), X(2))
    b.call_ext(3, "lists", "keyfind")
    b.is_eq_exact(99, X(0), lit_new_z)
    b.move(Y(4), X(0))
    b.is_eq_exact(99, X(0), lit_app_expect)
    b.move(Y(5), X(0))
    b.is_eq_exact(99, X(0), lit_12_34)

    b.put_tuple2(X(0), [b.A("ok"), Y(6)])
    b.deallocate(7)
    b.ret()

    # gc_churn/1
    b.label(5)
    b.func_info("gc_churn", 1)
    b.label(6)
    b.is_eq_exact(7, X(0), I(0))
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(7)
    b.test_heap(5, 1)
    b.put_tuple2(X(1), [X(0), I(1), I(2), I(3)])
    b.gc_bif2(99, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 6)

    # Error-trace exports: lists:keymember/3
    b.label(11)
    b.func_info("badarg_keymember_pos0", 0)
    b.label(12)
    b.move(b.A("a"), X(0))
    b.move(I(0), X(1))
    b.move(NIL(), X(2))
    b.call_ext_only(3, "lists", "keymember")

    b.label(15)
    b.func_info("badarg_keymember_pos_neg", 0)
    b.label(16)
    b.move(b.A("a"), X(0))
    b.move(I(-1), X(1))
    b.move(NIL(), X(2))
    b.call_ext_only(3, "lists", "keymember")

    b.label(19)
    b.func_info("badarg_keymember_pos_atom", 0)
    b.label(20)
    b.move(b.A("a"), X(0))
    b.move(b.A("one"), X(1))
    b.move(NIL(), X(2))
    b.call_ext_only(3, "lists", "keymember")

    b.label(23)
    b.func_info("badarg_keymember_nonlist", 0)
    b.label(24)
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(I(42), X(2))
    b.call_ext_only(3, "lists", "keymember")

    b.label(27)
    b.func_info("badarg_keymember_improper", 0)
    b.label(28)
    b.test_heap(5, 0)
    b.put_tuple2(X(3), [b.A("x"), I(1)])
    b.put_list(X(3), b.A("tail"), X(2))
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.call_ext_only(3, "lists", "keymember")

    # Error-trace exports: lists:keyreplace/4
    b.label(31)
    b.func_info("badarg_keyreplace_pos0", 0)
    b.label(32)
    b.move(b.A("a"), X(0))
    b.move(I(0), X(1))
    b.move(NIL(), X(2))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keyreplace")

    b.label(35)
    b.func_info("badarg_keyreplace_pos_neg", 0)
    b.label(36)
    b.move(b.A("a"), X(0))
    b.move(I(-2), X(1))
    b.move(NIL(), X(2))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keyreplace")

    b.label(39)
    b.func_info("badarg_keyreplace_pos_atom", 0)
    b.label(40)
    b.move(b.A("a"), X(0))
    b.move(b.A("pos"), X(1))
    b.move(NIL(), X(2))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keyreplace")

    b.label(43)
    b.func_info("badarg_keyreplace_nontuple", 0)
    b.label(44)
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(NIL(), X(2))
    b.move(b.A("not_a_tuple"), X(3))
    b.call_ext_only(4, "lists", "keyreplace")

    b.label(47)
    b.func_info("badarg_keyreplace_nonlist", 0)
    b.label(48)
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(I(9), X(2))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keyreplace")

    b.label(51)
    b.func_info("badarg_keyreplace_improper", 0)
    b.label(52)
    b.test_heap(5, 0)
    b.put_tuple2(X(4), [b.A("x"), I(1)])
    b.put_list(X(4), b.A("tail"), X(2))
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keyreplace")

    b.label(55)
    b.func_info("badarg_keyreplace_imp_after", 0)
    b.label(56)
    b.test_heap(5, 0)
    b.put_tuple2(X(4), [b.A("a"), I(1)])
    b.put_list(X(4), b.A("bad_tail"), X(2))
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keyreplace")

    # Error-trace exports: lists:keystore/4
    b.label(59)
    b.func_info("badarg_keystore_pos0", 0)
    b.label(60)
    b.move(b.A("a"), X(0))
    b.move(I(0), X(1))
    b.move(NIL(), X(2))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keystore")

    b.label(63)
    b.func_info("badarg_keystore_pos_neg", 0)
    b.label(64)
    b.move(b.A("a"), X(0))
    b.move(I(-3), X(1))
    b.move(NIL(), X(2))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keystore")

    b.label(67)
    b.func_info("badarg_keystore_pos_atom", 0)
    b.label(68)
    b.move(b.A("a"), X(0))
    b.move(b.A("pos"), X(1))
    b.move(NIL(), X(2))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keystore")

    b.label(71)
    b.func_info("badarg_keystore_nontuple", 0)
    b.label(72)
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(NIL(), X(2))
    b.move(I(123), X(3))
    b.call_ext_only(4, "lists", "keystore")

    b.label(75)
    b.func_info("badarg_keystore_nonlist", 0)
    b.label(76)
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(b.A("bad"), X(2))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keystore")

    b.label(79)
    b.func_info("badarg_keystore_improper", 0)
    b.label(80)
    b.test_heap(5, 0)
    b.put_tuple2(X(4), [b.A("x"), I(1)])
    b.put_list(X(4), I(7), X(2))
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keystore")

    b.label(83)
    b.func_info("badarg_keystore_imp_after", 0)
    b.label(84)
    b.test_heap(5, 0)
    b.put_tuple2(X(4), [b.A("a"), I(1)])
    b.put_list(X(4), I(7), X(2))
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(lit_new_a, X(3))
    b.call_ext_only(4, "lists", "keystore")

    # Error-trace exports: lists:append/2
    b.label(87)
    b.func_info("badarg_append_nonlist", 0)
    b.label(88)
    b.move(I(42), X(0))
    b.move(NIL(), X(1))
    b.call_ext_only(2, "lists", "append")

    b.label(91)
    b.func_info("badarg_append_improper", 0)
    b.label(92)
    b.test_heap(2, 0)
    b.put_list(I(1), I(2), X(0))
    b.move(lit_app_right, X(1))
    b.call_ext_only(2, "lists", "append")

    # Error-trace exports: lists:flatten/1
    b.label(95)
    b.func_info("badarg_flatten_nonlist", 0)
    b.label(96)
    b.move(I(42), X(0))
    b.call_ext_only(1, "lists", "flatten")

    b.label(99)
    b.func_info("badarg_flatten_improper_top", 0)
    b.label(100)
    b.test_heap(2, 0)
    b.put_list(I(1), b.A("bad"), X(0))
    b.call_ext_only(1, "lists", "flatten")

    b.label(103)
    b.func_info("badarg_flatten_improper_nested", 0)
    b.label(104)
    b.test_heap(4, 0)
    b.put_list(I(2), b.A("bad"), X(1))
    b.put_list(X(1), NIL(), X(0))
    b.call_ext_only(1, "lists", "flatten")

    # flatten_depth_ok/0: 17 wrappers (depth 0..16 == BEAM_COPY_MAX_DEPTH) -> {ok, 42}
    b.label(107)
    b.func_info("flatten_depth_ok", 0)
    b.label(108)
    b.allocate(0, 0)
    b.move(I(17), X(0))
    b.move(I(42), X(1))
    b.call(2, 132)
    b.call_ext(1, "lists", "flatten")
    b.get_list(X(0), X(1), X(2))
    b.is_eq_exact(99, X(1), I(42))
    b.is_nil(99, X(2))
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(0)
    b.ret()

    # badarg_flatten_depth_overflow/0: 18 wrappers (depth 17 > BEAM_COPY_MAX_DEPTH) -> badarg
    b.label(111)
    b.func_info("badarg_flatten_depth_overflow", 0)
    b.label(112)
    b.allocate(0, 0)
    b.move(I(18), X(0))
    b.move(I(42), X(1))
    b.call(2, 132)
    b.deallocate(0)
    b.call_ext_only(1, "lists", "flatten")

    # flatten_exp_dag/0: A0=[1], A_{k}=[A_{k-1}, A_{k-1}] up to k=11 -> 2048 leaves -> heap_limit
    b.label(115)
    b.func_info("flatten_exp_dag", 0)
    b.label(116)
    b.allocate(0, 0)
    b.test_heap(2, 0)
    b.put_list(I(1), NIL(), X(1))
    b.move(I(11), X(0))
    b.call(2, 136)
    b.deallocate(0)
    b.call_ext_only(1, "lists", "flatten")

    # flatten_arg/1: helper for direct forged-cycle tests from C harness
    b.label(119)
    b.func_info("flatten_arg", 1)
    b.label(120)
    b.call_ext_only(1, "lists", "flatten")

    # lists_unknown/0: fail closed with cap_denied
    b.label(123)
    b.func_info("lists_unknown", 0)
    b.label(124)
    b.call_ext_only(0, "lists", "unknown_w11")

    # grow_test/0: force 3p -> 4p dynamic arena growth via build_big(100, [])
    b.label(127)
    b.func_info("grow_test", 0)
    b.label(128)
    b.allocate(4, 0)
    b.move(lit_kv_list, Y(0))
    b.move(lit_nested, Y(1))
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 140)
    b.move(X(0), Y(2))

    # Exercise keyreplace/4, keystore/4, append/2, flatten/1 across grown arena
    b.move(b.A("a"), X(0))
    b.move(I(1), X(1))
    b.move(Y(0), X(2))
    b.move(lit_new_a, X(3))
    b.call_ext(4, "lists", "keyreplace")
    b.get_list(X(0), X(1), X(2))
    b.get_list(X(2), X(1), X(2))
    b.get_list(X(2), X(1), X(2))
    b.is_eq_exact(99, X(1), lit_new_a)

    b.move(b.A("z"), X(0))
    b.move(I(1), X(1))
    b.move(Y(0), X(2))
    b.move(lit_new_z, X(3))
    b.call_ext(4, "lists", "keystore")
    b.move(X(0), X(2))
    b.move(b.A("z"), X(0))
    b.move(I(1), X(1))
    b.call_ext(3, "lists", "keyfind")
    b.is_eq_exact(99, X(0), lit_new_z)

    b.move(lit_app_left, X(0))
    b.move(lit_app_right, X(1))
    b.call_ext(2, "lists", "append")
    b.is_eq_exact(99, X(0), lit_app_expect)

    b.move(Y(1), X(0))
    b.call_ext(1, "lists", "flatten")
    b.is_eq_exact(99, X(0), lit_12_34)

    # Sum 99 + 77 + 1 + 2 + 3 + 4 = 186
    b.put_tuple2(X(0), [b.A("ok"), I(186)])
    b.deallocate(4)
    b.ret()

    # wrap_nest/2: (N, Acc) wraps Acc in N nested singleton lists
    b.label(131)
    b.func_info("wrap_nest", 2)
    b.label(132)
    b.is_eq_exact(133, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(133)
    b.test_heap(2, 2)
    b.put_list(X(1), NIL(), X(1))
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 132)

    # build_dag/2: (N, Acc) -> [Acc, Acc] repeated N times
    b.label(135)
    b.func_info("build_dag", 2)
    b.label(136)
    b.is_eq_exact(137, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(137)
    b.test_heap(4, 2)
    b.put_list(X(1), NIL(), X(2))
    b.put_list(X(1), X(2), X(1))
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 136)

    # build_big/2: builds a 100-element list of 4-tuples (> 512 words live)
    b.label(139)
    b.func_info("build_big", 2)
    b.label(140)
    b.is_eq_exact(141, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(141)
    b.test_heap(8, 2)
    b.put_tuple2(X(2), [X(0), I(1), I(2), I(3)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(99, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 140)

    b.int_code_end()
    return b.build()


def build_w12_lists_hof() -> bytes:
    """Wave 12: lists:{map/2, filter/2, foldl/3} via iterative trampoline."""
    b = BeamBuilder("w12_lists_hof")

    # Pre-assigned compact labels (<= 200, well under BEAM_MAX_LABELS=256)
    b.export("main", 0, 2)
    b.export("preempt_main", 0, 22)
    b.export("peer_worker", 1, 26)
    b.export("grow_test", 0, 30)
    b.export("tail_map", 0, 34)
    b.export("fun_crash", 0, 38)
    b.export("lists_unknown", 0, 42)
    b.export("map_arg", 1, 46)
    b.export("filter_arg", 1, 50)
    b.export("foldl_arg", 1, 54)
    b.export("badarg_map_nonfun", 0, 60)
    b.export("badarg_map_nonfun_empty", 0, 64)
    b.export("badarg_map_badarity", 0, 68)
    b.export("badarg_map_badarity_empty", 0, 72)
    b.export("badarg_map_nonlist", 0, 76)
    b.export("badarg_map_improper", 0, 80)
    b.export("badarg_filter_nonfun", 0, 84)
    b.export("badarg_filter_badarity", 0, 88)
    b.export("badarg_filter_badarity_empty", 0, 92)
    b.export("badarg_filter_nonlist", 0, 96)
    b.export("badarg_filter_improper", 0, 100)
    b.export("badfilter_case_clause", 0, 104)
    b.export("badfilter_case_clause_tuple", 0, 108)
    b.export("badarg_foldl_nonfun", 0, 112)
    b.export("badarg_foldl_badarity", 0, 116)
    b.export("badarg_foldl_badarity_empty", 0, 120)
    b.export("badarg_foldl_nonlist", 0, 124)
    b.export("badarg_foldl_improper", 0, 128)

    # Literals
    lit_1234 = b.lit([1, 2, 3, 4])
    lit_map_exp = b.lit([13, 16, 19, 22])
    lit_10_20_30 = b.lit([10, 20, 30])
    lit_lit_map_exp = b.lit([15, 25, 35])
    lit_nested_in = b.lit([[1, 2], [3, 4]])
    lit_nested_exp = b.lit([[2, 4], [6, 8]])
    lit_filter_exp = b.lit([5, 8])
    lit_23456 = b.lit([2, 3, 4, 5, 6])
    lit_even_exp = b.lit([2, 4, 6])
    lit_135 = b.lit([1, 3, 5])
    lit_24 = b.lit([2, 4])
    lit_456 = b.lit([4, 5, 6])
    lit_rev_exp = b.lit([30, 20, 10])
    lit_1_to_10 = b.lit([1, 2, 3, 4, 5, 6, 7, 8, 9, 10])
    lit_imp_12_3 = b.lit([1, 2, 3])  # unused placeholder replaced by heap improper
    lit_bad_tup = b.lit((AtomRef("nope"), 7))
    del lit_imp_12_3

    # Lambda table (FunT)
    f_scale_bias = b.fun_entry("scale_bias", 1, 141, 1)      # env: {Scale, Bias}
    f_add_off = b.fun_entry("add_off", 1, 143, 1)            # env: Offset
    f_double = b.fun_entry("double", 1, 145, 0)              # fun(X) -> X * 2
    f_nested_map = b.fun_entry("nested_map", 1, 147, 1)      # env: f_double
    f_in_range = b.fun_entry("in_range", 1, 149, 1)          # env: {Lo, Hi}
    f_is_even = b.fun_entry("is_even", 1, 152, 0)            # fun(X) -> X rem 2 =:= 0
    f_fold_mul_add = b.fun_entry("fold_mul_add", 2, 154, 1)  # env: Mul
    f_fold_sum = b.fun_entry("fold_sum", 2, 156, 0)          # fun(X, Acc) -> Acc + X
    f_fold_cons = b.fun_entry("fold_cons", 2, 158, 0)        # fun(X, Acc) -> [X | Acc]
    f_burn_map = b.fun_entry("burn_map", 1, 160, 1)          # env: {Mul, Add} + GC churn
    f_grow_wrap = b.fun_entry("grow_wrap", 1, 162, 2)        # env: Tag, Offset
    f_sum_t3 = b.fun_entry("sum_t3", 2, 177, 0)              # fun({_Tag, _X, V}, Acc) -> Acc + V
    f_id1 = b.fun_entry("id1", 1, 164, 0)                    # fun(X) -> X
    f_bad_tup = b.fun_entry("bad_tup", 1, 166, 0)            # fun(_) -> {nope, 7}
    f_boom2 = b.fun_entry("boom2", 1, 168, 0)                # fun(2) -> error(boom); X -> X

    # ------------------------------------------------------------------
    # main/0 -> {ok, 1451}
    # ------------------------------------------------------------------
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(7, 0)
    b.move(I(0), Y(6))  # checksum

    # Build heap list L1 = [1, 2, 3, 4] in Y(0) and heap env {3, 10} in Y(1)
    b.test_heap(11, 0)
    b.put_list(I(4), NIL(), X(0))
    b.put_list(I(3), X(0), X(0))
    b.put_list(I(2), X(0), X(0))
    b.put_list(I(1), X(0), Y(0))
    b.put_tuple2(Y(1), [I(3), I(10)])

    # f_scale_bias closure in Y(2)
    b.make_fun3(f_scale_bias, Y(2), [Y(1)])

    # 1. lists:map(Fun, []) -> []
    b.move(Y(2), X(0))
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "map")
    b.is_eq_exact(199, X(0), NIL())
    b.gc_bif2(199, 0, "erlang", "+", Y(6), I(1), Y(6))

    # 2. lists:map(Fun, [1,2,3,4]) -> [13,16,19,22]
    b.move(Y(2), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "lists", "map")
    b.is_eq_exact(199, X(0), lit_map_exp)
    # Verify input list Y(0) is immutable
    b.is_eq_exact(199, Y(0), lit_1234)
    b.gc_bif2(199, 0, "erlang", "+", Y(6), I(70), Y(6))

    # 3. lists:map on literal [10,20,30] with closure capturing 5
    b.move(I(5), X(0))
    b.make_fun3(f_add_off, X(0), [X(0)])
    b.move(lit_10_20_30, X(1))
    b.call_ext(2, "lists", "map")
    b.is_eq_exact(199, X(0), lit_lit_map_exp)

    # 4. Nested lists:map inside lists:map: [[1,2],[3,4]] -> [[2,4],[6,8]]
    b.make_fun3(f_double, X(0), [])
    b.make_fun3(f_nested_map, X(0), [X(0)])
    b.move(lit_nested_in, X(1))
    b.call_ext(2, "lists", "map")
    b.is_eq_exact(199, X(0), lit_nested_exp)
    b.gc_bif2(199, 0, "erlang", "+", Y(6), I(20), Y(6))

    # 5. lists:filter/2: empty, heap with boxed env {4, 8}, literal evens, all-false, all-true
    b.test_heap(19, 0)
    b.put_tuple2(X(0), [I(4), I(8)])
    b.make_fun3(f_in_range, Y(3), [X(0)])
    b.put_list(I(9), NIL(), X(0))
    b.put_list(I(3), X(0), X(0))
    b.put_list(I(8), X(0), X(0))
    b.put_list(I(2), X(0), X(0))
    b.put_list(I(5), X(0), X(0))
    b.put_list(I(1), X(0), Y(4))

    b.move(Y(3), X(0))
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "filter")
    b.is_eq_exact(199, X(0), NIL())

    b.move(Y(3), X(0))
    b.move(Y(4), X(1))
    b.call_ext(2, "lists", "filter")
    b.is_eq_exact(199, X(0), lit_filter_exp)
    b.gc_bif2(199, 0, "erlang", "+", Y(6), I(13), Y(6))

    b.make_fun3(f_is_even, Y(5), [])
    b.move(Y(5), X(0))
    b.move(lit_23456, X(1))
    b.call_ext(2, "lists", "filter")
    b.is_eq_exact(199, X(0), lit_even_exp)
    b.gc_bif2(199, 0, "erlang", "+", Y(6), I(12), Y(6))

    b.move(Y(5), X(0))
    b.move(lit_135, X(1))
    b.call_ext(2, "lists", "filter")
    b.is_eq_exact(199, X(0), NIL())

    b.move(Y(5), X(0))
    b.move(lit_24, X(1))
    b.call_ext(2, "lists", "filter")
    b.is_eq_exact(199, X(0), lit_24)

    # 6. lists:foldl/3: empty, non-commutative left-to-right, literal sum, boxed acc reverse
    b.move(I(10), X(0))
    b.make_fun3(f_fold_mul_add, Y(3), [X(0)])
    b.move(Y(3), X(0))
    b.move(I(77), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "lists", "foldl")
    b.is_eq_exact(199, X(0), I(77))
    b.gc_bif2(199, 0, "erlang", "+", Y(6), X(0), Y(6))

    b.test_heap(6, 0)
    b.put_list(I(3), NIL(), X(2))
    b.put_list(I(2), X(2), X(2))
    b.put_list(I(1), X(2), X(2))
    b.move(Y(3), X(0))
    b.move(I(0), X(1))
    b.call_ext(3, "lists", "foldl")
    b.is_eq_exact(199, X(0), I(123))
    b.gc_bif2(199, 0, "erlang", "+", Y(6), X(0), Y(6))

    b.make_fun3(f_fold_sum, Y(4), [])
    b.move(Y(4), X(0))
    b.move(I(10), X(1))
    b.move(lit_456, X(2))
    b.call_ext(3, "lists", "foldl")
    b.is_eq_exact(199, X(0), I(25))
    b.gc_bif2(199, 0, "erlang", "+", Y(6), X(0), Y(6))

    b.make_fun3(f_fold_cons, X(0), [])
    b.move(NIL(), X(1))
    b.move(lit_10_20_30, X(2))
    b.call_ext(3, "lists", "foldl")
    b.is_eq_exact(199, X(0), lit_rev_exp)

    # 7. GC survival: closure captures boxed {2, 100} and burns heap on every element
    b.test_heap(3, 0)
    b.put_tuple2(X(0), [I(2), I(100)])
    b.make_fun3(f_burn_map, X(0), [X(0)])
    b.move(lit_1_to_10, X(1))
    b.call_ext(2, "lists", "map")
    b.move(X(0), X(2))
    b.move(Y(4), X(0))
    b.move(I(0), X(1))
    b.call_ext(3, "lists", "foldl")
    b.is_eq_exact(199, X(0), I(1110))
    b.gc_bif2(199, 0, "erlang", "+", Y(6), X(0), Y(6))

    b.test_heap(3, 0)
    b.put_tuple2(X(0), [b.A("ok"), Y(6)])
    b.deallocate(7)
    b.ret()

    # ------------------------------------------------------------------
    # preempt_main/0: spawns peer_worker(Self), runs 100-elem foldl, receives peer reply
    # ------------------------------------------------------------------
    b.label(21)
    b.func_info("preempt_main", 0)
    b.label(22)
    b.allocate(2, 0)
    b.bif0("erlang", "self", X(0))
    b.test_heap(2, 1)
    b.put_list(X(0), NIL(), X(2))
    b.move(b.A("w12_lists_hof"), X(0))
    b.move(b.A("peer_worker"), X(1))
    b.call_ext(3, "erlang", "spawn")

    # Build list [1..100] in X(0) via helper label 171
    b.move(I(100), X(0))
    b.move(NIL(), X(1))
    b.call(2, 171)
    b.move(X(0), X(2))
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(I(0), X(1))
    b.call_ext(3, "lists", "foldl")
    b.move(X(0), Y(0))  # 5050

    b.label(23)
    b.loop_rec(24, X(0))
    b.is_tuple(199, X(0))
    b.test_arity(199, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(199, X(1), b.A("peer_done"))
    b.get_tuple_element(X(0), 1, Y(1))
    b.remove_message()
    b.test_heap(6, 0)
    b.put_tuple2(X(1), [Y(0), Y(1)])
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(2)
    b.ret()
    b.label(24)
    b.wait(23)

    # ------------------------------------------------------------------
    # peer_worker/1: runs short foldl and sends {peer_done, 123} to Parent
    # ------------------------------------------------------------------
    b.label(25)
    b.func_info("peer_worker", 1)
    b.label(26)
    b.allocate(1, 1)
    b.move(X(0), Y(0))
    b.move(I(10), X(0))
    b.make_fun3(f_fold_mul_add, X(0), [X(0)])
    b.move(I(0), X(1))
    b.test_heap(6, 2)
    b.put_list(I(3), NIL(), X(2))
    b.put_list(I(2), X(2), X(2))
    b.put_list(I(1), X(2), X(2))
    b.call_ext(3, "lists", "foldl")
    b.test_heap(3, 1)
    b.put_tuple2(X(1), [b.A("peer_done"), X(0)])
    b.move(Y(0), X(0))
    b.send()
    b.move(b.A("ok"), X(0))
    b.deallocate(1)
    b.ret()

    # ------------------------------------------------------------------
    # grow_test/0: 160-element lists:map producing 3-tuples -> 3p->4p->5p growth
    # ------------------------------------------------------------------
    b.label(29)
    b.func_info("grow_test", 0)
    b.label(30)
    b.allocate(1, 0)
    b.move(I(160), X(0))
    b.move(NIL(), X(1))
    b.call(2, 171)
    b.move(X(0), Y(0))
    b.move(b.A("item"), X(0))
    b.move(I(10), X(1))
    b.make_fun3(f_grow_wrap, X(0), [X(0), X(1)])
    b.move(Y(0), X(1))
    b.call_ext(2, "lists", "map")
    # Check head tuple {item, 1, 11}, then foldl summing elem 2 across all 160 tuples -> 14480
    b.get_list(X(0), X(1), X(2))
    b.get_tuple_element(X(1), 0, X(3))
    b.is_eq_exact(199, X(3), b.A("item"))
    b.get_tuple_element(X(1), 1, X(3))
    b.is_eq_exact(199, X(3), I(1))
    b.get_tuple_element(X(1), 2, X(3))
    b.is_eq_exact(199, X(3), I(11))
    b.move(X(0), X(2))
    b.make_fun3(f_sum_t3, X(0), [])
    b.move(I(0), X(1))
    b.call_ext(3, "lists", "foldl")
    b.test_heap(3, 1)
    b.put_tuple2(X(0), [b.A("ok"), X(0)])
    b.deallocate(1)
    b.ret()

    # ------------------------------------------------------------------
    # tail_map/0: tail-call lists:map/2 directly with BEAM_CP_SENTINEL
    # ------------------------------------------------------------------
    b.label(33)
    b.func_info("tail_map", 0)
    b.label(34)
    b.make_fun3(f_double, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "map")

    # ------------------------------------------------------------------
    # fun_crash/0: closure raises erlang:error(boom) on element 2
    # ------------------------------------------------------------------
    b.label(37)
    b.func_info("fun_crash", 0)
    b.label(38)
    b.allocate(0, 0)
    b.make_fun3(f_boom2, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_last(2, "lists", "map", 0)

    # ------------------------------------------------------------------
    # lists_unknown/0: unknown lists:* still denied with cap_denied
    # ------------------------------------------------------------------
    b.label(41)
    b.func_info("lists_unknown", 0)
    b.label(42)
    b.make_fun3(f_id1, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext_only(2, "lists", "unknown_w12")

    # ------------------------------------------------------------------
    # map_arg/1, filter_arg/1, foldl_arg/1 (for forged cycle tests)
    # ------------------------------------------------------------------
    b.label(45)
    b.func_info("map_arg", 1)
    b.label(46)
    b.move(X(0), X(1))
    b.make_fun3(f_id1, X(0), [])
    b.call_ext_only(2, "lists", "map")

    b.label(49)
    b.func_info("filter_arg", 1)
    b.label(50)
    b.move(X(0), X(1))
    b.make_fun3(f_is_even, X(0), [])
    b.call_ext_only(2, "lists", "filter")

    b.label(53)
    b.func_info("foldl_arg", 1)
    b.label(54)
    b.move(X(0), X(2))
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(I(0), X(1))
    b.call_ext_only(3, "lists", "foldl")

    # ------------------------------------------------------------------
    # Negative error cases
    # ------------------------------------------------------------------
    # badarg_map_nonfun/0
    b.label(59)
    b.func_info("badarg_map_nonfun", 0)
    b.label(60)
    b.move(I(42), X(0))
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "map")

    # badarg_map_nonfun_empty/0
    b.label(63)
    b.func_info("badarg_map_nonfun_empty", 0)
    b.label(64)
    b.move(b.A("ok"), X(0))
    b.move(NIL(), X(1))
    b.call_ext_only(2, "lists", "map")

    # badarg_map_badarity/0
    b.label(67)
    b.func_info("badarg_map_badarity", 0)
    b.label(68)
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "map")

    # badarg_map_badarity_empty/0
    b.label(71)
    b.func_info("badarg_map_badarity_empty", 0)
    b.label(72)
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext_only(2, "lists", "map")

    # badarg_map_nonlist/0
    b.label(75)
    b.func_info("badarg_map_nonlist", 0)
    b.label(76)
    b.make_fun3(f_id1, X(0), [])
    b.move(I(42), X(1))
    b.call_ext_only(2, "lists", "map")

    # badarg_map_improper/0
    b.label(79)
    b.func_info("badarg_map_improper", 0)
    b.label(80)
    b.test_heap(4, 0)
    b.put_list(I(2), I(3), X(1))
    b.put_list(I(1), X(1), X(1))
    b.make_fun3(f_id1, X(0), [])
    b.call_ext_only(2, "lists", "map")

    # badarg_filter_nonfun/0
    b.label(83)
    b.func_info("badarg_filter_nonfun", 0)
    b.label(84)
    b.move(b.A("not_a_fun"), X(0))
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "filter")

    # badarg_filter_badarity/0
    b.label(87)
    b.func_info("badarg_filter_badarity", 0)
    b.label(88)
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "filter")

    # badarg_filter_badarity_empty/0
    b.label(91)
    b.func_info("badarg_filter_badarity_empty", 0)
    b.label(92)
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext_only(2, "lists", "filter")

    # badarg_filter_nonlist/0
    b.label(95)
    b.func_info("badarg_filter_nonlist", 0)
    b.label(96)
    b.make_fun3(f_is_even, X(0), [])
    b.move(I(99), X(1))
    b.call_ext_only(2, "lists", "filter")

    # badarg_filter_improper/0
    b.label(99)
    b.func_info("badarg_filter_improper", 0)
    b.label(100)
    b.test_heap(4, 0)
    b.put_list(I(2), I(3), X(1))
    b.put_list(I(1), X(1), X(1))
    b.make_fun3(f_is_even, X(0), [])
    b.call_ext_only(2, "lists", "filter")

    # badfilter_case_clause/0
    b.label(103)
    b.func_info("badfilter_case_clause", 0)
    b.label(104)
    b.make_fun3(f_id1, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "filter")

    # badfilter_case_clause_tuple/0
    b.label(107)
    b.func_info("badfilter_case_clause_tuple", 0)
    b.label(108)
    b.make_fun3(f_bad_tup, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "filter")

    # badarg_foldl_nonfun/0
    b.label(111)
    b.func_info("badarg_foldl_nonfun", 0)
    b.label(112)
    b.move(lit_bad_tup, X(0))
    b.move(I(0), X(1))
    b.move(lit_1234, X(2))
    b.call_ext_only(3, "lists", "foldl")

    # badarg_foldl_badarity/0
    b.label(115)
    b.func_info("badarg_foldl_badarity", 0)
    b.label(116)
    b.make_fun3(f_id1, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_1234, X(2))
    b.call_ext_only(3, "lists", "foldl")

    # badarg_foldl_badarity_empty/0
    b.label(119)
    b.func_info("badarg_foldl_badarity_empty", 0)
    b.label(120)
    b.make_fun3(f_id1, X(0), [])
    b.move(I(0), X(1))
    b.move(NIL(), X(2))
    b.call_ext_only(3, "lists", "foldl")

    # badarg_foldl_nonlist/0
    b.label(123)
    b.func_info("badarg_foldl_nonlist", 0)
    b.label(124)
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(I(0), X(1))
    b.move(b.A("bad"), X(2))
    b.call_ext_only(3, "lists", "foldl")

    # badarg_foldl_improper/0
    b.label(127)
    b.func_info("badarg_foldl_improper", 0)
    b.label(128)
    b.test_heap(4, 0)
    b.put_list(I(2), I(3), X(2))
    b.put_list(I(1), X(2), X(2))
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(I(0), X(1))
    b.call_ext_only(3, "lists", "foldl")

    # ------------------------------------------------------------------
    # Lambda bodies
    # ------------------------------------------------------------------
    # scale_bias(X) with env X1 = {Scale, Bias}
    b.label(140)
    b.func_info("scale_bias", 2)
    b.label(141)
    b.get_tuple_element(X(1), 0, X(2))
    b.get_tuple_element(X(1), 1, X(3))
    b.gc_bif2(199, 4, "erlang", "*", X(0), X(2), X(0))
    b.gc_bif2(199, 4, "erlang", "+", X(0), X(3), X(0))
    b.ret()

    # add_off(X) with env X1 = Offset
    b.label(142)
    b.func_info("add_off", 2)
    b.label(143)
    b.gc_bif2(199, 2, "erlang", "+", X(0), X(1), X(0))
    b.ret()

    # double(X) -> X * 2
    b.label(144)
    b.func_info("double", 1)
    b.label(145)
    b.gc_bif2(199, 1, "erlang", "*", X(0), I(2), X(0))
    b.ret()

    # nested_map(InnerList) with env X1 = f_double
    b.label(146)
    b.func_info("nested_map", 2)
    b.label(147)
    b.move(X(0), X(2))
    b.move(X(1), X(0))
    b.move(X(2), X(1))
    b.call_ext_only(2, "lists", "map")

    # in_range(X) with env X1 = {Lo, Hi}
    b.label(148)
    b.func_info("in_range", 2)
    b.label(149)
    b.get_tuple_element(X(1), 0, X(2))
    b.get_tuple_element(X(1), 1, X(3))
    b.bif2(199, "erlang", ">=", X(0), X(2), X(4))
    b.is_eq_exact(150, X(4), b.A("true"))
    b.bif2(199, "erlang", "=<", X(0), X(3), X(0))
    b.ret()
    b.label(150)
    b.move(b.A("false"), X(0))
    b.ret()

    # is_even(X) -> X rem 2 =:= 0
    b.label(151)
    b.func_info("is_even", 1)
    b.label(152)
    b.gc_bif2(199, 1, "erlang", "rem", X(0), I(2), X(0))
    b.bif2(199, "erlang", "=:=", X(0), I(0), X(0))
    b.ret()

    # fold_mul_add(X, Acc) with env X2 = Mul -> Acc * Mul + X
    b.label(153)
    b.func_info("fold_mul_add", 3)
    b.label(154)
    b.gc_bif2(199, 3, "erlang", "*", X(1), X(2), X(1))
    b.gc_bif2(199, 2, "erlang", "+", X(1), X(0), X(0))
    b.ret()

    # fold_sum(X, Acc) -> Acc + X
    b.label(155)
    b.func_info("fold_sum", 2)
    b.label(156)
    b.gc_bif2(199, 2, "erlang", "+", X(1), X(0), X(0))
    b.ret()

    # fold_cons(X, Acc) -> [X | Acc]
    b.label(157)
    b.func_info("fold_cons", 2)
    b.label(158)
    b.test_heap(2, 2)
    b.put_list(X(0), X(1), X(0))
    b.ret()

    # burn_map(X) with env X1 = {Mul, Add}: allocates 60 words garbage to force GC
    b.label(159)
    b.func_info("burn_map", 2)
    b.label(160)
    b.allocate(2, 2)
    b.move(X(0), Y(0))
    b.move(X(1), Y(1))
    b.move(I(12), X(0))
    b.call(1, 174)  # burn 12 * 5 = 60 words of garbage
    b.get_tuple_element(Y(1), 0, X(2))
    b.get_tuple_element(Y(1), 1, X(3))
    b.gc_bif2(199, 4, "erlang", "*", Y(0), X(2), X(0))
    b.gc_bif2(199, 4, "erlang", "+", X(0), X(3), X(0))
    b.deallocate(2)
    b.ret()

    # grow_wrap(X) with env X1 = Tag, X2 = Offset -> {Tag, X, X + Offset}
    b.label(161)
    b.func_info("grow_wrap", 3)
    b.label(162)
    b.gc_bif2(199, 3, "erlang", "+", X(0), X(2), X(3))
    b.test_heap(4, 4)
    b.put_tuple2(X(0), [X(1), X(0), X(3)])
    b.ret()

    # id1(X) -> X
    b.label(163)
    b.func_info("id1", 1)
    b.label(164)
    b.ret()

    # bad_tup(_) -> {nope, 7}
    b.label(165)
    b.func_info("bad_tup", 1)
    b.label(166)
    b.move(lit_bad_tup, X(0))
    b.ret()

    # boom2(X) -> if X =:= 2 -> erlang:error(boom); true -> X end
    b.label(167)
    b.func_info("boom2", 1)
    b.label(168)
    b.is_ne_exact(169, X(0), I(2))
    b.move(b.A("boom"), X(0))
    b.call_ext_only(1, "erlang", "error")
    b.label(169)
    b.ret()

    # ------------------------------------------------------------------
    # Helpers: build_seq(N, Acc) -> [1..N | Acc], burn(N) -> ok
    # ------------------------------------------------------------------
    b.label(170)
    b.func_info("build_seq", 2)
    b.label(171)
    b.is_eq_exact(172, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(172)
    b.test_heap(2, 2)
    b.put_list(X(0), X(1), X(1))
    b.gc_bif2(199, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 171)

    b.label(173)
    b.func_info("burn", 1)
    b.label(174)
    b.is_eq_exact(175, X(0), I(0))
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(175)
    b.test_heap(5, 1)
    b.put_tuple2(X(1), [X(0), I(1), I(2), I(3)])
    b.gc_bif2(199, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 174)

    # sum_t3({_Tag, _X, V}, Acc) -> Acc + V
    b.label(176)
    b.func_info("sum_t3", 2)
    b.label(177)
    b.get_tuple_element(X(0), 2, X(2))
    b.gc_bif2(199, 3, "erlang", "+", X(1), X(2), X(0))
    b.ret()

    # Assert trap
    b.label(199)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w13_lists_hof2() -> bytes:
    """Wave 13: lists:{foldr/3, any/2, all/2, foreach/2} via iterative trampoline."""
    b = BeamBuilder("w13_lists_hof2")

    # Pre-assigned compact labels (<= 220, under BEAM_MAX_LABELS=256)
    b.export("main", 0, 2)
    b.export("preempt_main", 0, 32)
    b.export("peer_worker", 1, 36)
    b.export("grow_test", 0, 40)
    b.export("foreach_gc_test", 0, 44)
    b.export("tail_foldr", 0, 48)
    b.export("tail_any", 0, 52)
    b.export("tail_all", 0, 56)
    b.export("tail_foreach", 0, 60)
    b.export("fun_crash_foldr", 0, 64)
    b.export("fun_crash_any", 0, 68)
    b.export("fun_crash_all", 0, 72)
    b.export("fun_crash_foreach", 0, 76)
    b.export("lists_unknown_foldr2", 0, 80)
    b.export("lists_unknown_any3", 0, 84)
    b.export("lists_foldr_heap_limit", 0, 88)
    b.export("badarg_foldr_nonfun", 0, 92)
    b.export("badarg_foldr_badarity", 0, 96)
    b.export("badarg_foldr_badarity_empty", 0, 100)
    b.export("badarg_foldr_nonlist", 0, 104)
    b.export("badarg_foldr_improper", 0, 108)
    b.export("badarg_any_nonfun", 0, 112)
    b.export("badarg_any_badarity", 0, 116)
    b.export("badarg_any_improper", 0, 120)
    b.export("badarg_all_nonfun", 0, 124)
    b.export("badarg_all_badarity", 0, 128)
    b.export("badarg_all_improper", 0, 132)
    b.export("badarg_foreach_nonfun", 0, 136)
    b.export("badarg_foreach_badarity", 0, 140)
    b.export("badarg_foreach_improper", 0, 144)
    b.export("badany_case_clause", 0, 148)
    b.export("badall_case_clause", 0, 152)
    b.export("badany_single_case_clause", 0, 156)
    b.export("badall_single_case_clause", 0, 160)

    # Literals
    lit_1234 = b.lit([1, 2, 3, 4])
    lit_789 = b.lit([7, 8, 9])
    lit_235 = b.lit([2, 3, 5])
    lit_nested = b.lit([[1, 2], [3, 4]])
    lit_2_99_100 = b.lit([2, 99, 100])
    lit_1_3_4_99 = b.lit([1, 3, 4, 99])
    lit_1_3_5_6 = b.lit([1, 3, 5, 6])
    lit_1_3_5 = b.lit([1, 3, 5])
    lit_10_20_30 = b.lit([10, 20, 30])
    lit_2_4_6 = b.lit([2, 4, 6])
    lit_1_99_2 = b.lit([1, 99, 2])
    lit_2_4_5_99 = b.lit([2, 4, 5, 99])
    lit_2_4_7 = b.lit([2, 4, 7])
    lit_bad_tup = b.lit((AtomRef("nope"), 9))

    # Lambda table (FunT) - 18 lambdas (<= BEAM_MAX_FUNS=32)
    f_cons = b.fun_entry("f_cons", 2, 171, 0)              # fun(X, A) -> [X | A]
    f_dec = b.fun_entry("f_dec", 2, 173, 0)                # fun(X, A) -> A * 10 + X
    f_dec_env = b.fun_entry("f_dec_env", 2, 175, 1)        # env: Mul; fun(X, A) -> A * Mul + X
    f_fold_sum = b.fun_entry("f_fold_sum", 2, 177, 0)      # fun(X, A) -> A + X
    f_nested = b.fun_entry("f_nested", 2, 179, 1)          # env: f_fold_sum; foldl(f_fold_sum, A, Row)
    f_is_even = b.fun_entry("f_is_even", 1, 181, 0)        # fun(X) -> X rem 2 =:= 0
    f_even_n99 = b.fun_entry("f_even_n99", 1, 183, 0)      # fun(99) -> badmatch; X -> X rem 2 =:= 0
    f_eq_env = b.fun_entry("f_eq_env", 1, 186, 1)          # env: Target; X =:= Target
    f_ge_env = b.fun_entry("f_ge_env", 1, 188, 1)          # env: Min; X >= Min
    f_any_send = b.fun_entry("f_any_send", 1, 190, 1)      # env: Self; Self ! {any, X}, X =:= 2
    f_all_send = b.fun_entry("f_all_send", 1, 192, 1)      # env: Self; Self ! {all, X}, X =:= 1
    f_fe_send = b.fun_entry("f_fe_send", 1, 194, 1)        # env: Self; Self ! {fe, X}, X * 100
    f_id1 = b.fun_entry("f_id1", 1, 196, 0)                # fun(X) -> X
    f_bad_tup = b.fun_entry("f_bad_tup", 1, 198, 0)        # fun(_) -> {nope, 9}
    f_boom1 = b.fun_entry("f_boom1", 1, 200, 0)            # fun(2) -> badmatch; X -> X
    f_boom2 = b.fun_entry("f_boom2", 2, 203, 0)            # fun(2, A) -> badmatch; (X, A) -> A + X
    f_sum_t3 = b.fun_entry("f_sum_t3", 2, 206, 0)          # fun({_Tag, _X, V}, A) -> A + V
    f_fe_burn = b.fun_entry("f_fe_burn", 1, 208, 1)        # env: Self; burn(8), Self ! {gc, X}, 42

    # ------------------------------------------------------------------
    # main/0 -> {ok, 6197}
    # ------------------------------------------------------------------
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(4, 0)
    b.move(I(0), Y(0))  # checksum
    b.bif0("erlang", "self", Y(1))

    # 1. foldr empty: fun(X, A) -> [X | A] end, 77, [] -> 77
    b.make_fun3(f_cons, X(0), [])
    b.move(I(77), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "lists", "foldr")
    b.is_eq_exact(250, X(0), I(77))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(77), Y(0))

    # 2. foldr single: fun(X, A) -> A * 10 + X end, 5, [3] -> 53
    b.test_heap(2, 0)
    b.put_list(I(3), NIL(), X(2))
    b.make_fun3(f_dec, X(0), [])
    b.move(I(5), X(1))
    b.call_ext(3, "lists", "foldr")
    b.is_eq_exact(250, X(0), I(53))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(53), Y(0))

    # 3. foldr cons identity: [1, 2, 3, 4] -> [1, 2, 3, 4] (+11)
    b.make_fun3(f_cons, X(0), [])
    b.move(NIL(), X(1))
    b.move(lit_1234, X(2))
    b.call_ext(3, "lists", "foldr")
    b.is_eq_exact(250, X(0), lit_1234)
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(11), Y(0))

    # 4. foldr math order-sensitive: [1,2,3,4], acc=0 -> 4321
    b.make_fun3(f_dec, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_1234, X(2))
    b.call_ext(3, "lists", "foldr")
    b.is_eq_exact(250, X(0), I(4321))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(4321), Y(0))

    # 5. foldr with closure env Mul=10 on [2, 3, 5] -> 532
    b.make_fun3(f_dec_env, X(0), [I(10)])
    b.move(I(0), X(1))
    b.move(lit_235, X(2))
    b.call_ext(3, "lists", "foldr")
    b.is_eq_exact(250, X(0), I(532))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(532), Y(0))

    # 6. nested HOF: foldr calling foldl over [[1,2],[3,4]] -> 10
    b.make_fun3(f_fold_sum, X(3), [])
    b.make_fun3(f_nested, X(0), [X(3)])
    b.move(I(0), X(1))
    b.move(lit_nested, X(2))
    b.call_ext(3, "lists", "foldr")
    b.is_eq_exact(250, X(0), I(10))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(10), Y(0))

    # 7. foldr on literal [7, 8, 9] -> 987
    b.make_fun3(f_dec, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_789, X(2))
    b.call_ext(3, "lists", "foldr")
    b.is_eq_exact(250, X(0), I(987))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(987), Y(0))

    # Checksum so far: 77 + 53 + 11 + 4321 + 532 + 10 + 987 = 5991

    # 8. any empty -> false (+1)
    b.make_fun3(f_is_even, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "any")
    b.is_eq_exact(250, X(0), b.A("false"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(1), Y(0))

    # 9. any short-circuit first: [2, 99, 100] -> true (+2)
    b.make_fun3(f_even_n99, X(0), [])
    b.move(lit_2_99_100, X(1))
    b.call_ext(2, "lists", "any")
    b.is_eq_exact(250, X(0), b.A("true"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(2), Y(0))

    # 10. any short-circuit mid: [1, 3, 4, 99] -> true (+4)
    b.make_fun3(f_even_n99, X(0), [])
    b.move(lit_1_3_4_99, X(1))
    b.call_ext(2, "lists", "any")
    b.is_eq_exact(250, X(0), b.A("true"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(4), Y(0))

    # 11. any last: [1, 3, 5, 6] -> true (+8)
    b.make_fun3(f_is_even, X(0), [])
    b.move(lit_1_3_5_6, X(1))
    b.call_ext(2, "lists", "any")
    b.is_eq_exact(250, X(0), b.A("true"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(8), Y(0))

    # 12. any none: [1, 3, 5] -> false (+16)
    b.make_fun3(f_is_even, X(0), [])
    b.move(lit_1_3_5, X(1))
    b.call_ext(2, "lists", "any")
    b.is_eq_exact(250, X(0), b.A("false"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(16), Y(0))

    # 13. any closure env Target=20 on [10, 20, 30] -> true (+32)
    b.make_fun3(f_eq_env, X(0), [I(20)])
    b.move(lit_10_20_30, X(1))
    b.call_ext(2, "lists", "any")
    b.is_eq_exact(250, X(0), b.A("true"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(32), Y(0))

    # 14. any short-circuit side-effect count: sends {any, 1}, {any, 2} only (+12)
    b.make_fun3(f_any_send, X(0), [Y(1)])
    b.move(lit_1234, X(1))
    b.call_ext(2, "lists", "any")
    b.is_eq_exact(250, X(0), b.A("true"))
    b.move(b.A("any"), X(0))
    b.move(I(1), X(1))
    b.call(2, 211)  # expect_tag_val(any, 1)
    b.move(b.A("any"), X(0))
    b.move(I(2), X(1))
    b.call(2, 211)  # expect_tag_val(any, 2)
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(12), Y(0))

    # 15. all empty -> true (+1)
    b.make_fun3(f_is_even, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "all")
    b.is_eq_exact(250, X(0), b.A("true"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(1), Y(0))

    # 16. all match: [2, 4, 6] -> true (+2)
    b.make_fun3(f_is_even, X(0), [])
    b.move(lit_2_4_6, X(1))
    b.call_ext(2, "lists", "all")
    b.is_eq_exact(250, X(0), b.A("true"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(2), Y(0))

    # 17. all short-circuit first: [1, 99, 2] -> false (+4)
    b.make_fun3(f_even_n99, X(0), [])
    b.move(lit_1_99_2, X(1))
    b.call_ext(2, "lists", "all")
    b.is_eq_exact(250, X(0), b.A("false"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(4), Y(0))

    # 18. all short-circuit mid: [2, 4, 5, 99] -> false (+8)
    b.make_fun3(f_even_n99, X(0), [])
    b.move(lit_2_4_5_99, X(1))
    b.call_ext(2, "lists", "all")
    b.is_eq_exact(250, X(0), b.A("false"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(8), Y(0))

    # 19. all last: [2, 4, 7] -> false (+16)
    b.make_fun3(f_is_even, X(0), [])
    b.move(lit_2_4_7, X(1))
    b.call_ext(2, "lists", "all")
    b.is_eq_exact(250, X(0), b.A("false"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(16), Y(0))

    # 20. all closure env Min=10 on [10, 20, 30] -> true (+32)
    b.make_fun3(f_ge_env, X(0), [I(10)])
    b.move(lit_10_20_30, X(1))
    b.call_ext(2, "lists", "all")
    b.is_eq_exact(250, X(0), b.A("true"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(32), Y(0))

    # 21. all short-circuit side-effect count: sends {all, 1}, {all, 2} only (+21)
    b.make_fun3(f_all_send, X(0), [Y(1)])
    b.move(lit_1234, X(1))
    b.call_ext(2, "lists", "all")
    b.is_eq_exact(250, X(0), b.A("false"))
    b.move(b.A("all"), X(0))
    b.move(I(1), X(1))
    b.call(2, 211)
    b.move(b.A("all"), X(0))
    b.move(I(2), X(1))
    b.call(2, 211)
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(21), Y(0))

    # 22. foreach empty -> ok (+5)
    b.make_fun3(f_id1, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "foreach")
    b.is_eq_exact(250, X(0), b.A("ok"))
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(5), Y(0))

    # 23. foreach left-to-right side effects & non-ok return ignored (+60)
    b.make_fun3(f_fe_send, X(0), [Y(1)])
    b.move(lit_10_20_30, X(1))
    b.call_ext(2, "lists", "foreach")
    b.is_eq_exact(250, X(0), b.A("ok"))
    b.move(b.A("fe"), X(0))
    b.move(I(10), X(1))
    b.call(2, 211)
    b.move(b.A("fe"), X(0))
    b.move(I(20), X(1))
    b.call(2, 211)
    b.move(b.A("fe"), X(0))
    b.move(I(30), X(1))
    b.call(2, 211)
    b.gc_bif2(250, 2, "erlang", "+", Y(0), I(60), Y(0))

    # Verify NO stray messages left in mailbox (neither {any,3} nor {all,3})
    b.loop_rec(3, X(0))
    b.badmatch(X(0))
    b.label(3)

    # Total: 5991 + 75 + 84 + 65 = 6215
    b.test_heap(3, 0)
    b.put_tuple2(X(0), [b.A("ok"), Y(0)])
    b.deallocate(4)
    b.ret()

    # ------------------------------------------------------------------
    # preempt_main/0 -> {ok, 120}
    # ------------------------------------------------------------------
    b.label(31)
    b.func_info("preempt_main", 0)
    b.label(32)
    b.allocate(2, 0)
    b.bif0("erlang", "self", X(1))
    b.test_heap(2, 2)
    b.put_list(X(1), NIL(), X(2))
    b.move(b.A("w13_lists_hof2"), X(0))
    b.move(b.A("peer_worker"), X(1))
    b.call_ext(3, "erlang", "spawn")
    b.move(X(0), Y(0))

    b.move(I(15), X(0))
    b.move(NIL(), X(1))
    b.call(2, 221)  # build_seq(15, [])
    b.move(X(0), Y(1))

    # foreach sending {gc, 1..15} to self with burn(8)
    b.bif0("erlang", "self", X(3))
    b.make_fun3(f_fe_burn, X(0), [X(3)])
    b.move(Y(1), X(1))
    b.call_ext(2, "lists", "foreach")
    b.is_eq_exact(250, X(0), b.A("ok"))

    # foldr summing 1..15 = 120
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(I(0), X(1))
    b.move(Y(1), X(2))
    b.call_ext(3, "lists", "foldr")
    b.is_eq_exact(250, X(0), I(120))
    b.move(X(0), Y(1))

    # Wait for peer {pong, 42} (skipping {gc, 1..15} via selective receive)
    b.label(33)
    b.loop_rec(34, X(0))
    b.is_tuple(37, X(0))
    b.test_arity(37, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(37, X(1), b.A("pong"))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(250, X(2), I(42))
    b.remove_message()
    b.test_heap(3, 0)
    b.put_tuple2(X(0), [b.A("ok"), Y(1)])
    b.deallocate(2)
    b.ret()
    b.label(37)
    b.loop_rec_end(33)
    b.label(34)
    b.wait(33)

    # peer_worker(Parent) -> Parent ! {pong, 42}
    b.label(35)
    b.func_info("peer_worker", 1)
    b.label(36)
    b.allocate(1, 1)
    b.move(X(0), Y(0))
    b.move(I(12), X(0))
    b.call(1, 226)  # burn(12)
    b.test_heap(3, 0)
    b.put_tuple2(X(1), [b.A("pong"), I(42)])
    b.move(Y(0), X(0))
    b.send()
    b.deallocate(1)
    b.ret()

    # ------------------------------------------------------------------
    # grow_test/0 -> {ok, 3240} (foldr reversing 80 tagged tuples across growth)
    # ------------------------------------------------------------------
    b.label(39)
    b.func_info("grow_test", 0)
    b.label(40)
    b.allocate(1, 0)
    b.move(I(80), X(0))
    b.move(NIL(), X(1))
    b.call(2, 231)  # build_tagged_seq(80, [])
    b.move(X(0), X(2))
    b.make_fun3(f_sum_t3, X(0), [])
    b.move(I(0), X(1))
    b.call_ext(3, "lists", "foldr")
    b.is_eq_exact(250, X(0), I(3240))
    b.test_heap(3, 1)
    b.put_tuple2(X(0), [b.A("ok"), X(0)])
    b.deallocate(1)
    b.ret()

    # ------------------------------------------------------------------
    # foreach_gc_test/0 -> {ok, 136} (16 elems with GC churn, verified FIFO)
    # ------------------------------------------------------------------
    b.label(43)
    b.func_info("foreach_gc_test", 0)
    b.label(44)
    b.allocate(2, 0)
    b.bif0("erlang", "self", Y(0))
    b.move(I(16), X(0))
    b.move(NIL(), X(1))
    b.call(2, 221)  # build_seq(16, [])
    b.move(X(0), X(1))
    b.make_fun3(f_fe_burn, X(0), [Y(0)])
    b.call_ext(2, "lists", "foreach")
    b.is_eq_exact(250, X(0), b.A("ok"))
    b.move(I(1), X(0))
    b.move(I(16), X(1))
    b.move(I(0), X(2))
    b.call(3, 236)  # drain_gc_seq(1, 16, 0) -> 136
    b.is_eq_exact(250, X(0), I(136))
    b.test_heap(3, 1)
    b.put_tuple2(X(0), [b.A("ok"), X(0)])
    b.deallocate(2)
    b.ret()

    # ------------------------------------------------------------------
    # Tail-position HOF calls (cp_pc == BEAM_CP_SENTINEL)
    # ------------------------------------------------------------------
    b.label(47)
    b.func_info("tail_foldr", 0)
    b.label(48)
    b.make_fun3(f_dec, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_1234, X(2))
    b.call_ext_only(3, "lists", "foldr")

    b.label(51)
    b.func_info("tail_any", 0)
    b.label(52)
    b.make_fun3(f_even_n99, X(0), [])
    b.move(lit_2_99_100, X(1))
    b.call_ext_only(2, "lists", "any")

    b.label(55)
    b.func_info("tail_all", 0)
    b.label(56)
    b.make_fun3(f_even_n99, X(0), [])
    b.move(lit_1_99_2, X(1))
    b.call_ext_only(2, "lists", "all")

    b.label(59)
    b.func_info("tail_foreach", 0)
    b.label(60)
    b.make_fun3(f_id1, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "foreach")

    # ------------------------------------------------------------------
    # Crash traces inside closures (must include {lists, HOF, Arity})
    # ------------------------------------------------------------------
    b.label(63)
    b.func_info("fun_crash_foldr", 0)
    b.label(64)
    b.make_fun3(f_boom2, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_1234, X(2))
    b.call_ext(3, "lists", "foldr")
    b.ret()

    b.label(67)
    b.func_info("fun_crash_any", 0)
    b.label(68)
    b.make_fun3(f_boom1, X(0), [])
    b.move(lit_2_99_100, X(1))
    b.call_ext(2, "lists", "any")
    b.ret()

    b.label(71)
    b.func_info("fun_crash_all", 0)
    b.label(72)
    b.make_fun3(f_boom1, X(0), [])
    b.move(lit_2_99_100, X(1))
    b.call_ext(2, "lists", "all")
    b.ret()

    b.label(75)
    b.func_info("fun_crash_foreach", 0)
    b.label(76)
    b.make_fun3(f_boom1, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext(2, "lists", "foreach")
    b.ret()

    # Unknown lists:* -> fail closed with cap_denied
    b.label(79)
    b.func_info("lists_unknown_foldr2", 0)
    b.label(80)
    b.move(I(1), X(0))
    b.move(NIL(), X(1))
    b.call_ext_only(2, "lists", "foldr")

    b.label(83)
    b.func_info("lists_unknown_any3", 0)
    b.label(84)
    b.move(I(1), X(0))
    b.move(I(2), X(1))
    b.move(NIL(), X(2))
    b.call_ext_only(3, "lists", "any")

    # foldr heap_limit check (reversing huge list under 3-page cap)
    b.label(87)
    b.func_info("lists_foldr_heap_limit", 0)
    b.label(88)
    b.allocate(0, 0)
    b.move(I(220), X(0))
    b.move(NIL(), X(1))
    b.call(2, 221)  # build_seq(220, [])
    b.move(X(0), X(2))
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(I(0), X(1))
    b.call_ext_last(3, "lists", "foldr", 0)

    # ------------------------------------------------------------------
    # Badarg & case_clause exports
    # ------------------------------------------------------------------
    b.label(91)
    b.func_info("badarg_foldr_nonfun", 0)
    b.label(92)
    b.move(b.A("not_a_fun"), X(0))
    b.move(I(0), X(1))
    b.move(lit_1234, X(2))
    b.call_ext_only(3, "lists", "foldr")

    b.label(95)
    b.func_info("badarg_foldr_badarity", 0)
    b.label(96)
    b.make_fun3(f_id1, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_1234, X(2))
    b.call_ext_only(3, "lists", "foldr")

    b.label(99)
    b.func_info("badarg_foldr_badarity_empty", 0)
    b.label(100)
    b.make_fun3(f_id1, X(0), [])
    b.move(I(0), X(1))
    b.move(NIL(), X(2))
    b.call_ext_only(3, "lists", "foldr")

    b.label(103)
    b.func_info("badarg_foldr_nonlist", 0)
    b.label(104)
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(I(0), X(1))
    b.move(I(42), X(2))
    b.call_ext_only(3, "lists", "foldr")

    b.label(107)
    b.func_info("badarg_foldr_improper", 0)
    b.label(108)
    b.test_heap(2, 0)
    b.put_list(I(1), I(2), X(2))
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(I(0), X(1))
    b.call_ext_only(3, "lists", "foldr")

    b.label(111)
    b.func_info("badarg_any_nonfun", 0)
    b.label(112)
    b.move(I(7), X(0))
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "any")

    b.label(115)
    b.func_info("badarg_any_badarity", 0)
    b.label(116)
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "any")

    b.label(119)
    b.func_info("badarg_any_improper", 0)
    b.label(120)
    b.test_heap(2, 0)
    b.put_list(I(2), I(3), X(1))
    b.make_fun3(f_is_even, X(0), [])
    b.call_ext_only(2, "lists", "any")

    b.label(123)
    b.func_info("badarg_all_nonfun", 0)
    b.label(124)
    b.move(b.A("bad"), X(0))
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "all")

    b.label(127)
    b.func_info("badarg_all_badarity", 0)
    b.label(128)
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "all")

    b.label(131)
    b.func_info("badarg_all_improper", 0)
    b.label(132)
    b.test_heap(2, 0)
    b.put_list(I(1), I(2), X(1))
    b.make_fun3(f_is_even, X(0), [])
    b.call_ext_only(2, "lists", "all")

    b.label(135)
    b.func_info("badarg_foreach_nonfun", 0)
    b.label(136)
    b.move(b.A("bad"), X(0))
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "foreach")

    b.label(139)
    b.func_info("badarg_foreach_badarity", 0)
    b.label(140)
    b.make_fun3(f_fold_sum, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "foreach")

    b.label(143)
    b.func_info("badarg_foreach_improper", 0)
    b.label(144)
    b.test_heap(2, 0)
    b.put_list(I(1), I(2), X(1))
    b.make_fun3(f_id1, X(0), [])
    b.call_ext_only(2, "lists", "foreach")

    b.label(147)
    b.func_info("badany_case_clause", 0)
    b.label(148)
    b.make_fun3(f_id1, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "any")

    b.label(151)
    b.func_info("badall_case_clause", 0)
    b.label(152)
    b.make_fun3(f_bad_tup, X(0), [])
    b.move(lit_1234, X(1))
    b.call_ext_only(2, "lists", "all")

    b.label(155)
    b.func_info("badany_single_case_clause", 0)
    b.label(156)
    b.test_heap(2, 0)
    b.put_list(I(42), NIL(), X(1))
    b.make_fun3(f_id1, X(0), [])
    b.call_ext_only(2, "lists", "any")

    b.label(159)
    b.func_info("badall_single_case_clause", 0)
    b.label(160)
    b.test_heap(2, 0)
    b.put_list(I(42), NIL(), X(1))
    b.make_fun3(f_id1, X(0), [])
    b.call_ext_only(2, "lists", "all")

    # ------------------------------------------------------------------
    # Lambdas
    # ------------------------------------------------------------------
    # f_cons(X, A) -> [X | A]
    b.label(170)
    b.func_info("f_cons", 2)
    b.label(171)
    b.test_heap(2, 2)
    b.put_list(X(0), X(1), X(0))
    b.ret()

    # f_dec(X, A) -> A * 10 + X
    b.label(172)
    b.func_info("f_dec", 2)
    b.label(173)
    b.gc_bif2(250, 2, "erlang", "*", X(1), I(10), X(1))
    b.gc_bif2(250, 2, "erlang", "+", X(1), X(0), X(0))
    b.ret()

    # f_dec_env(X, A, Mul) -> A * Mul + X
    b.label(174)
    b.func_info("f_dec_env", 3)
    b.label(175)
    b.gc_bif2(250, 3, "erlang", "*", X(1), X(2), X(1))
    b.gc_bif2(250, 2, "erlang", "+", X(1), X(0), X(0))
    b.ret()

    # f_fold_sum(X, A) -> A + X
    b.label(176)
    b.func_info("f_fold_sum", 2)
    b.label(177)
    b.gc_bif2(250, 2, "erlang", "+", X(1), X(0), X(0))
    b.ret()

    # f_nested(Row, Acc, SumFun) -> lists:foldl(SumFun, Acc, Row)
    b.label(178)
    b.func_info("f_nested", 3)
    b.label(179)
    b.move(X(0), X(3))  # Row
    b.move(X(2), X(0))  # SumFun
    b.move(X(3), X(2))  # Row
    b.call_ext_only(3, "lists", "foldl")

    # f_is_even(X) -> X rem 2 =:= 0
    b.label(180)
    b.func_info("f_is_even", 1)
    b.label(181)
    b.gc_bif2(250, 1, "erlang", "rem", X(0), I(2), X(0))
    b.bif2(250, "erlang", "=:=", X(0), I(0), X(0))
    b.ret()

    # f_even_n99(99) -> badmatch; (X) -> X rem 2 =:= 0
    b.label(182)
    b.func_info("f_even_n99", 1)
    b.label(183)
    b.is_eq_exact(184, X(0), I(99))
    b.badmatch(X(0))
    b.label(184)
    b.gc_bif2(250, 1, "erlang", "rem", X(0), I(2), X(0))
    b.bif2(250, "erlang", "=:=", X(0), I(0), X(0))
    b.ret()

    # f_eq_env(X, Target) -> X =:= Target
    b.label(185)
    b.func_info("f_eq_env", 2)
    b.label(186)
    b.bif2(250, "erlang", "=:=", X(0), X(1), X(0))
    b.ret()

    # f_ge_env(X, Min) -> X >= Min
    b.label(187)
    b.func_info("f_ge_env", 2)
    b.label(188)
    b.bif2(250, "erlang", ">=", X(0), X(1), X(0))
    b.ret()

    # f_any_send(X, Self) -> Self ! {any, X}, X =:= 2
    b.label(189)
    b.func_info("f_any_send", 2)
    b.label(190)
    b.allocate(1, 2)
    b.move(X(0), Y(0))
    b.test_heap(3, 2)
    b.put_tuple2(X(2), [b.A("any"), X(0)])
    b.move(X(1), X(0))
    b.move(X(2), X(1))
    b.send()
    b.bif2(250, "erlang", "=:=", Y(0), I(2), X(0))
    b.deallocate(1)
    b.ret()

    # f_all_send(X, Self) -> Self ! {all, X}, X =:= 1
    b.label(191)
    b.func_info("f_all_send", 2)
    b.label(192)
    b.allocate(1, 2)
    b.move(X(0), Y(0))
    b.test_heap(3, 2)
    b.put_tuple2(X(2), [b.A("all"), X(0)])
    b.move(X(1), X(0))
    b.move(X(2), X(1))
    b.send()
    b.bif2(250, "erlang", "=:=", Y(0), I(1), X(0))
    b.deallocate(1)
    b.ret()

    # f_fe_send(X, Self) -> Self ! {fe, X}, X * 100
    b.label(193)
    b.func_info("f_fe_send", 2)
    b.label(194)
    b.allocate(1, 2)
    b.move(X(0), Y(0))
    b.test_heap(3, 2)
    b.put_tuple2(X(2), [b.A("fe"), X(0)])
    b.move(X(1), X(0))
    b.move(X(2), X(1))
    b.send()
    b.gc_bif2(250, 0, "erlang", "*", Y(0), I(100), X(0))
    b.deallocate(1)
    b.ret()

    # f_id1(X) -> X
    b.label(195)
    b.func_info("f_id1", 1)
    b.label(196)
    b.ret()

    # f_bad_tup(_) -> {nope, 9}
    b.label(197)
    b.func_info("f_bad_tup", 1)
    b.label(198)
    b.move(lit_bad_tup, X(0))
    b.ret()

    # f_boom1(2) -> badmatch; (X) -> X
    b.label(199)
    b.func_info("f_boom1", 1)
    b.label(200)
    b.is_eq_exact(201, X(0), I(2))
    b.badmatch(X(0))
    b.label(201)
    b.ret()

    # f_boom2(2, A) -> badmatch; (X, A) -> A + X
    b.label(202)
    b.func_info("f_boom2", 2)
    b.label(203)
    b.is_eq_exact(204, X(0), I(2))
    b.badmatch(X(0))
    b.label(204)
    b.gc_bif2(250, 2, "erlang", "+", X(1), X(0), X(0))
    b.ret()

    # f_sum_t3({_Tag, _X, V}, A) -> A + V
    b.label(205)
    b.func_info("f_sum_t3", 2)
    b.label(206)
    b.get_tuple_element(X(0), 2, X(2))
    b.gc_bif2(250, 2, "erlang", "+", X(1), X(2), X(0))
    b.ret()

    # f_fe_burn(X, Self) -> burn(16), Self ! {gc, X}, 42
    b.label(207)
    b.func_info("f_fe_burn", 2)
    b.label(208)
    b.allocate(2, 2)
    b.move(X(0), Y(0))
    b.move(X(1), Y(1))
    b.move(I(16), X(0))
    b.call(1, 226)  # burn(16)
    b.test_heap(3, 0)
    b.put_tuple2(X(1), [b.A("gc"), Y(0)])
    b.move(Y(1), X(0))
    b.send()
    b.move(I(42), X(0))
    b.deallocate(2)
    b.ret()

    # ------------------------------------------------------------------
    # Helpers
    # ------------------------------------------------------------------
    # expect_tag_val(Tag, Val) -> ok (asserts next message in mailbox is {Tag, Val})
    b.label(210)
    b.func_info("expect_tag_val", 2)
    b.label(211)
    b.loop_rec(250, X(2))
    b.is_tuple(250, X(2))
    b.test_arity(250, X(2), 2)
    b.get_tuple_element(X(2), 0, X(3))
    b.is_eq_exact(250, X(3), X(0))
    b.get_tuple_element(X(2), 1, X(3))
    b.is_eq_exact(250, X(3), X(1))
    b.remove_message()
    b.move(b.A("ok"), X(0))
    b.ret()

    # build_seq(N, Acc) -> [1..N | Acc]
    b.label(220)
    b.func_info("build_seq", 2)
    b.label(221)
    b.is_eq_exact(222, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(222)
    b.test_heap(2, 2)
    b.put_list(X(0), X(1), X(1))
    b.gc_bif2(250, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 221)

    # burn(N) -> ok
    b.label(225)
    b.func_info("burn", 1)
    b.label(226)
    b.is_eq_exact(227, X(0), I(0))
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(227)
    b.test_heap(5, 1)
    b.put_tuple2(X(1), [X(0), I(1), I(2), I(3)])
    b.gc_bif2(250, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 226)

    # build_tagged_seq(N, Acc) -> [{t, 1, 1}, ..., {t, N, N} | Acc]
    b.label(230)
    b.func_info("build_tagged_seq", 2)
    b.label(231)
    b.is_eq_exact(232, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(232)
    b.test_heap(6, 2)
    b.put_tuple2(X(2), [b.A("t"), X(0), X(0)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(250, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 231)

    # drain_gc_seq(Cur, Max, Sum) -> Sum
    b.label(235)
    b.func_info("drain_gc_seq", 3)
    b.label(236)
    b.bif2(250, "erlang", ">", X(0), X(1), X(3))
    b.is_eq_exact(237, X(3), b.A("true"))
    b.move(X(2), X(0))
    b.ret()
    b.label(237)
    b.loop_rec(250, X(3))
    b.is_tuple(250, X(3))
    b.test_arity(250, X(3), 2)
    b.get_tuple_element(X(3), 0, X(4))
    b.is_eq_exact(250, X(4), b.A("gc"))
    b.get_tuple_element(X(3), 1, X(4))
    b.is_eq_exact(250, X(4), X(0))
    b.remove_message()
    b.gc_bif2(250, 3, "erlang", "+", X(2), X(0), X(2))
    b.gc_bif2(250, 3, "erlang", "+", X(0), I(1), X(0))
    b.call_only(3, 236)

    # Assert trap
    b.label(250)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w14_maps_hof() -> bytes:
    """Wave 14: maps:{fold/3, map/2, filter/2} via iterative BEAM_HOF_MOD_ID trampoline."""
    b = BeamBuilder("w14_maps_hof")

    # Pre-assigned compact labels (<= 250, under BEAM_MAX_LABELS=256)
    b.export("main", 0, 2)
    b.export("tail_fold", 0, 32)
    b.export("tail_map", 0, 36)
    b.export("tail_filter", 0, 40)
    b.export("preempt_main", 0, 44)
    b.export("peer_worker", 1, 48)
    b.export("grow_map_test", 0, 52)
    b.export("grow_filter_test", 0, 56)
    b.export("grow_fold_test", 0, 60)
    b.export("fun_crash_fold", 0, 64)
    b.export("fun_crash_map", 0, 68)
    b.export("fun_crash_filter", 0, 72)
    b.export("badfilter_case_clause", 0, 76)
    b.export("badfilter_single_case_clause", 0, 80)
    b.export("badmap_fold", 0, 84)
    b.export("badmap_map", 0, 88)
    b.export("badmap_filter", 0, 92)
    b.export("badarg_fold_nonfun", 0, 96)
    b.export("badarg_fold_badarity", 0, 100)
    b.export("badarg_fold_badarity_empty", 0, 104)
    b.export("badarg_fold_nonfun_nonmap", 0, 108)
    b.export("badarg_map_nonfun", 0, 112)
    b.export("badarg_map_badarity", 0, 116)
    b.export("badarg_map_badarity_empty", 0, 120)
    b.export("badarg_filter_nonfun", 0, 124)
    b.export("badarg_filter_badarity", 0, 128)
    b.export("badarg_filter_badarity_empty", 0, 132)
    b.export("badarg_fold_nontail", 0, 136)
    b.export("badarg_map_nontail", 0, 140)
    b.export("badarg_filter_nontail", 0, 144)
    b.export("maps_unknown_fold2", 0, 148)
    b.export("maps_unknown_map3", 0, 152)
    b.export("maps_unknown_filter1", 0, 156)
    b.export("maps_fold_heap_limit", 0, 160)

    # Literals
    lit_empty = b.lit({})
    lit_a5 = b.lit({AtomRef("a"): 5})
    lit_x4 = b.lit({AtomRef("x"): 4})
    lit_ab = b.lit({AtomRef("a"): 1, AtomRef("b"): 2})
    lit_abc_123 = b.lit({AtomRef("a"): 1, AtomRef("b"): 2, AtomRef("c"): 3})
    lit_abc_135 = b.lit({AtomRef("a"): 1, AtomRef("b"): 3, AtomRef("c"): 5})
    lit_abc_10 = b.lit({AtomRef("a"): 10, AtomRef("b"): 20, AtomRef("c"): 30})
    lit_abcd = b.lit({AtomRef("a"): 1, AtomRef("b"): 2, AtomRef("c"): 3, AtomRef("d"): 4})
    lit_nested = b.lit({AtomRef("a"): [1, 2], AtomRef("b"): [3, 4]})
    lit_12_list = b.lit([1, 2])
    lit_bad_tup = b.lit((AtomRef("nope"), 9))

    # Lambda table (FunT) - 26 lambdas (<= BEAM_MAX_FUNS=32)
    f_dec3 = b.fun_entry("f_dec3", 3, 171, 0)              # fun(_K, V, A) -> A * 10 + V
    f_sum3 = b.fun_entry("f_sum3", 3, 173, 0)              # fun(_K, V, A) -> A + V
    f_sum3_env = b.fun_entry("f_sum3_env", 3, 175, 1)      # env: Bias; A + V + Bias
    f_sum2_list = b.fun_entry("f_sum2_list", 2, 177, 0)    # fun(X, A) -> A + X
    f_nested = b.fun_entry("f_nested", 3, 179, 1)          # env: f_sum2_list; lists:foldl(f, A, V)
    f_cons_kv = b.fun_entry("f_cons_kv", 3, 181, 0)        # fun(K, V, A) -> [{K, V} | A]
    f_mul3 = b.fun_entry("f_mul3", 2, 183, 0)              # fun(_K, V) -> V * 3
    f_add_env = b.fun_entry("f_add_env", 2, 185, 1)        # env: Bias; V + Bias
    f_tup2 = b.fun_entry("f_tup2", 2, 187, 0)              # fun(K, V) -> {K, V * 2}
    f_mul2 = b.fun_entry("f_mul2", 2, 189, 0)              # fun(_K, V) -> V * 2
    f_gt0 = b.fun_entry("f_gt0", 2, 191, 0)                # fun(_K, V) -> V > 0
    f_gt100 = b.fun_entry("f_gt100", 2, 193, 0)            # fun(_K, V) -> V > 100
    f_even2 = b.fun_entry("f_even2", 2, 195, 0)            # fun(_K, V) -> V rem 2 =:= 0
    f_ge_env = b.fun_entry("f_ge_env", 2, 197, 1)          # env: Min; V >= Min
    f_key_b = b.fun_entry("f_key_b", 2, 199, 0)            # fun(K, _V) -> K =:= b
    f_sq2 = b.fun_entry("f_sq2", 2, 201, 0)                # fun(_K, V) -> V * V
    f_preempt = b.fun_entry("f_preempt", 3, 203, 1)        # env: Self; burn(4), Self ! {m, K}, A + V
    f_grow_map = b.fun_entry("f_grow_map", 2, 205, 0)      # fun(K, V) -> burn(20), {K, V * 2}
    f_grow_flt = b.fun_entry("f_grow_flt", 2, 207, 0)      # fun(K, V) -> burn(20), V rem 2 =:= 0
    f_boom3 = b.fun_entry("f_boom3", 3, 209, 0)            # fun(_, 2, _) -> badmatch; (_, V, A) -> A + V
    f_boom2 = b.fun_entry("f_boom2", 2, 212, 0)            # fun(_, 2) -> badmatch; (_, V) -> V
    f_bad_tup = b.fun_entry("f_bad_tup", 2, 215, 0)        # fun(_, _) -> {nope, 9}
    f_bad_42 = b.fun_entry("f_bad_42", 2, 217, 0)          # fun(_, _) -> 42
    f_id1 = b.fun_entry("f_id1", 1, 219, 0)                # fun(X) -> X
    f_big_map = b.fun_entry("f_big_map", 2, 221, 0)        # fun(K, V) -> 16-tuple (forces heap_limit on 3p)
    f_cons_kv_grow = b.fun_entry("f_cons_kv_grow", 3, 223, 0)  # fun(K, V, A) -> burn(20), [{K, V} | A]

    # ------------------------------------------------------------------
    # main/0 -> {ok, 2514}
    # ------------------------------------------------------------------
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(4, 0)
    b.move(I(0), Y(0))  # checksum

    # 1. maps:fold empty -> 77
    b.make_fun3(f_dec3, X(0), [])
    b.move(I(77), X(1))
    b.move(lit_empty, X(2))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(77))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 2. maps:fold single #{a => 5}, init 3 -> 35
    b.make_fun3(f_dec3, X(0), [])
    b.move(I(3), X(1))
    b.move(lit_a5, X(2))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(35))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 3. maps:fold multi #{a => 10, b => 20, c => 30}, init 100 -> 160
    b.make_fun3(f_sum3, X(0), [])
    b.move(I(100), X(1))
    b.move(lit_abc_10, X(2))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(160))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 4. maps:fold closure with env Bias=7 over #{a=>1,b=>2,c=>3}, init 0 -> 27
    b.make_fun3(f_sum3_env, X(0), [I(7)])
    b.move(I(0), X(1))
    b.move(lit_abc_123, X(2))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(27))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 5. maps:fold nested with lists:foldl over #{a=>[1,2], b=>[3,4]} -> 10
    b.make_fun3(f_sum2_list, X(1), [])
    b.make_fun3(f_nested, X(0), [X(1)])
    b.move(I(0), X(1))
    b.move(lit_nested, X(2))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(10))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 6. maps:fold boxed list accumulator [{K, V} | Acc] -> length 3
    b.make_fun3(f_cons_kv, X(0), [])
    b.move(NIL(), X(1))
    b.move(lit_abc_123, X(2))
    b.call_ext(3, "maps", "fold")
    b.move(I(0), X(1))
    b.call(2, 241)
    b.is_eq_exact(250, X(0), I(3))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 7. maps:fold 32-pair map sum(1..32) -> 528 (build once into Y(3))
    b.move(I(32), X(0))
    b.move(lit_empty, X(1))
    b.call(2, 236)
    b.move(X(0), Y(3))
    b.make_fun3(f_sum3, X(0), [])
    b.move(I(0), X(1))
    b.move(Y(3), X(2))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(528))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 8. maps:map empty #{} -> #{} (+1)
    b.make_fun3(f_mul3, X(0), [])
    b.move(lit_empty, X(1))
    b.call_ext(2, "maps", "map")
    b.is_map(250, X(0))
    b.bif1(250, "maps", "size", X(0), X(0))
    b.is_eq_exact(250, X(0), I(0))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), I(1), Y(0))

    # 9. maps:map single #{x => 4} * 3 -> #{x => 12} (+12)
    b.make_fun3(f_mul3, X(0), [])
    b.move(lit_x4, X(1))
    b.call_ext(2, "maps", "map")
    b.get_map_elements(250, X(0), [(b.A("x"), X(1))])
    b.is_eq_exact(250, X(1), I(12))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(1), Y(0))

    # 10. maps:map env Bias=10 on #{a=>1,b=>2,c=>3}, verify original immutable (+36+6=42)
    b.move(lit_abc_123, Y(1))
    b.make_fun3(f_add_env, X(0), [I(10)])
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "map")
    b.get_map_elements(250, X(0), [(b.A("a"), X(1)), (b.A("b"), X(2)), (b.A("c"), X(3))])
    b.is_eq_exact(250, X(1), I(11))
    b.is_eq_exact(250, X(2), I(12))
    b.is_eq_exact(250, X(3), I(13))
    b.gc_bif2(250, 4, "erlang", "+", X(1), X(2), X(4))
    b.gc_bif2(250, 5, "erlang", "+", X(4), X(3), X(4))
    b.gc_bif2(250, 5, "erlang", "+", Y(0), X(4), Y(0))
    # Verify original map untouched
    b.get_map_elements(250, Y(1), [(b.A("a"), X(1)), (b.A("b"), X(2)), (b.A("c"), X(3))])
    b.is_eq_exact(250, X(1), I(1))
    b.is_eq_exact(250, X(2), I(2))
    b.is_eq_exact(250, X(3), I(3))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), I(6), Y(0))

    # 11. maps:map boxed tuple values {K, V*2} on #{a=>1,b=>2} (+6)
    b.make_fun3(f_tup2, X(0), [])
    b.move(lit_ab, X(1))
    b.call_ext(2, "maps", "map")
    b.get_map_elements(250, X(0), [(b.A("a"), X(1)), (b.A("b"), X(2))])
    b.is_tuple(250, X(1))
    b.test_arity(250, X(1), 2)
    b.get_tuple_element(X(1), 0, X(3))
    b.is_eq_exact(250, X(3), b.A("a"))
    b.get_tuple_element(X(1), 1, X(3))
    b.is_eq_exact(250, X(3), I(2))
    b.is_tuple(250, X(2))
    b.test_arity(250, X(2), 2)
    b.get_tuple_element(X(2), 0, X(4))
    b.is_eq_exact(250, X(4), b.A("b"))
    b.get_tuple_element(X(2), 1, X(4))
    b.is_eq_exact(250, X(4), I(4))
    b.gc_bif2(250, 5, "erlang", "+", X(3), X(4), X(5))
    b.gc_bif2(250, 6, "erlang", "+", Y(0), X(5), Y(0))

    # 12. maps:map 32-pair map * 2 -> fold sum = 1056
    b.make_fun3(f_mul2, X(0), [])
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "map")
    b.move(X(0), X(2))
    b.make_fun3(f_sum3, X(0), [])
    b.move(I(0), X(1))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(1056))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 13. maps:filter empty #{} -> #{} (+1)
    b.make_fun3(f_gt0, X(0), [])
    b.move(lit_empty, X(1))
    b.call_ext(2, "maps", "filter")
    b.is_map(250, X(0))
    b.bif1(250, "maps", "size", X(0), X(0))
    b.is_eq_exact(250, X(0), I(0))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), I(1), Y(0))

    # 14. maps:filter all kept -> size 3 (+3)
    b.make_fun3(f_gt0, X(0), [])
    b.move(lit_abc_123, X(1))
    b.call_ext(2, "maps", "filter")
    b.bif1(250, "maps", "size", X(0), X(0))
    b.is_eq_exact(250, X(0), I(3))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 15. maps:filter none kept -> size 0 (+2)
    b.make_fun3(f_gt100, X(0), [])
    b.move(lit_abc_123, X(1))
    b.call_ext(2, "maps", "filter")
    b.is_map(250, X(0))
    b.bif1(250, "maps", "size", X(0), X(0))
    b.is_eq_exact(250, X(0), I(0))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), I(2), Y(0))

    # 16. maps:filter evens on #{a=>1,b=>2,c=>3,d=>4} (+2+6+4=12)
    b.move(lit_abcd, Y(1))
    b.make_fun3(f_even2, X(0), [])
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "filter")
    b.bif1(250, "maps", "size", X(0), X(1))
    b.is_eq_exact(250, X(1), I(2))
    b.get_map_elements(250, X(0), [(b.A("b"), X(2)), (b.A("d"), X(3))])
    b.is_eq_exact(250, X(2), I(2))
    b.is_eq_exact(250, X(3), I(4))
    b.bif1(250, "maps", "size", Y(1), X(4))
    b.is_eq_exact(250, X(4), I(4))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), I(12), Y(0))

    # 17. maps:filter env Min=3 on #{a=>1,b=>3,c=>5} (+2+8=10)
    b.make_fun3(f_ge_env, X(0), [I(3)])
    b.move(lit_abc_135, X(1))
    b.call_ext(2, "maps", "filter")
    b.bif1(250, "maps", "size", X(0), X(1))
    b.is_eq_exact(250, X(1), I(2))
    b.get_map_elements(250, X(0), [(b.A("b"), X(2)), (b.A("c"), X(3))])
    b.is_eq_exact(250, X(2), I(3))
    b.is_eq_exact(250, X(3), I(5))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), I(10), Y(0))

    # 18. maps:filter key predicate K =:= b on #{a=>10,b=>20,c=>30} (+1+20=21)
    b.make_fun3(f_key_b, X(0), [])
    b.move(lit_abc_10, X(1))
    b.call_ext(2, "maps", "filter")
    b.bif1(250, "maps", "size", X(0), X(1))
    b.is_eq_exact(250, X(1), I(1))
    b.get_map_elements(250, X(0), [(b.A("b"), X(2))])
    b.is_eq_exact(250, X(2), I(20))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), I(21), Y(0))

    # 19. maps:filter 32-pair map evens -> size 16, sum 272 (+288)
    b.make_fun3(f_even2, X(0), [])
    b.move(Y(3), X(1))
    b.call_ext(2, "maps", "filter")
    b.move(X(0), Y(2))
    b.bif1(250, "maps", "size", Y(2), X(1))
    b.is_eq_exact(250, X(1), I(16))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(1), Y(0))
    b.make_fun3(f_sum3, X(0), [])
    b.move(I(0), X(1))
    b.move(Y(2), X(2))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(272))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # 20. Pipeline filter(evens) -> map(sq) -> fold(sum) on 1..10 -> 220
    b.move(I(10), X(0))
    b.move(lit_empty, X(1))
    b.call(2, 236)
    b.move(X(0), X(1))
    b.make_fun3(f_even2, X(0), [])
    b.call_ext(2, "maps", "filter")
    b.move(X(0), X(1))
    b.make_fun3(f_sq2, X(0), [])
    b.call_ext(2, "maps", "map")
    b.move(X(0), X(2))
    b.make_fun3(f_sum3, X(0), [])
    b.move(I(0), X(1))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(220))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), X(0), Y(0))

    # Return {ok, 2514}
    b.is_eq_exact(250, Y(0), I(2514))
    b.test_heap(3, 0)
    b.put_tuple2(X(0), [b.A("ok"), Y(0)])
    b.deallocate(4)
    b.ret()

    # ------------------------------------------------------------------
    # Tail-call exports (call_ext_only with sentinel CP)
    # ------------------------------------------------------------------
    b.label(31)
    b.func_info("tail_fold", 0)
    b.label(32)
    b.make_fun3(f_sum3, X(0), [])
    b.move(I(100), X(1))
    b.move(lit_abc_10, X(2))
    b.call_ext_only(3, "maps", "fold")

    b.label(35)
    b.func_info("tail_map", 0)
    b.label(36)
    b.make_fun3(f_mul2, X(0), [])
    b.move(lit_ab, X(1))
    b.call_ext_only(2, "maps", "map")

    b.label(39)
    b.func_info("tail_filter", 0)
    b.label(40)
    b.make_fun3(f_even2, X(0), [])
    b.move(lit_ab, X(1))
    b.call_ext_only(2, "maps", "filter")

    # ------------------------------------------------------------------
    # Preemption test: spawn peer, fold 16-pair map sending {m, K}
    # ------------------------------------------------------------------
    b.label(43)
    b.func_info("preempt_main", 0)
    b.label(44)
    b.allocate(2, 0)
    b.bif0("erlang", "self", Y(0))
    b.move(b.A("w14_maps_hof"), X(0))
    b.move(b.A("peer_worker"), X(1))
    b.test_heap(2, 0)
    b.put_list(Y(0), NIL(), X(2))
    b.call_ext(3, "erlang", "spawn")
    b.move(X(0), Y(1))
    b.move(I(16), X(0))
    b.move(lit_empty, X(1))
    b.call(2, 236)
    b.move(X(0), X(2))
    b.make_fun3(f_preempt, X(0), [Y(1)])
    b.move(I(0), X(1))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(136))  # sum(1..16)
    # Wait for peer done message
    b.label(45)
    b.loop_rec(46, X(1))
    b.is_eq_exact(46, X(1), b.A("peer_done"))
    b.remove_message()
    b.move(I(136), X(0))
    b.deallocate(2)
    b.ret()
    b.label(46)
    b.wait(45)

    b.label(47)
    b.func_info("peer_worker", 1)
    b.label(48)
    b.allocate(2, 1)
    b.move(X(0), Y(0))
    b.move(I(0), Y(1))
    b.label(49)
    b.loop_rec(50, X(1))
    b.is_tuple(250, X(1))
    b.test_arity(250, X(1), 2)
    b.get_tuple_element(X(1), 0, X(2))
    b.is_eq_exact(250, X(2), b.A("m"))
    b.remove_message()
    b.gc_bif2(250, 0, "erlang", "+", Y(1), I(1), Y(1))
    b.is_eq_exact(49, Y(1), I(16))
    b.move(Y(0), X(0))
    b.move(b.A("peer_done"), X(1))
    b.send()
    b.deallocate(2)
    b.ret()
    b.label(50)
    b.wait(49)

    # ------------------------------------------------------------------
    # Dynamic arena growth + Cheney GC stress tests
    # ------------------------------------------------------------------
    b.label(51)
    b.func_info("grow_map_test", 0)
    b.label(52)
    b.allocate(1, 0)
    b.move(I(32), X(0))
    b.move(lit_empty, X(1))
    b.call(2, 236)
    b.move(X(0), X(1))
    b.make_fun3(f_grow_map, X(0), [])
    b.call_ext(2, "maps", "map")
    b.move(X(0), Y(0))
    b.bif1(250, "maps", "size", Y(0), X(1))
    b.is_eq_exact(250, X(1), I(32))
    b.get_map_elements(250, Y(0), [(I(1), X(1)), (I(16), X(2)), (I(32), X(3))])
    b.is_tuple(250, X(1))
    b.get_tuple_element(X(1), 1, X(1))
    b.is_eq_exact(250, X(1), I(2))
    b.is_tuple(250, X(2))
    b.get_tuple_element(X(2), 1, X(2))
    b.is_eq_exact(250, X(2), I(32))
    b.is_tuple(250, X(3))
    b.get_tuple_element(X(3), 1, X(3))
    b.is_eq_exact(250, X(3), I(64))
    b.move(I(98), X(0))
    b.deallocate(1)
    b.ret()

    b.label(55)
    b.func_info("grow_filter_test", 0)
    b.label(56)
    b.allocate(1, 0)
    b.move(I(32), X(0))
    b.move(lit_empty, X(1))
    b.call(2, 236)
    b.move(X(0), X(1))
    b.make_fun3(f_grow_flt, X(0), [])
    b.call_ext(2, "maps", "filter")
    b.move(X(0), Y(0))
    b.bif1(250, "maps", "size", Y(0), X(1))
    b.is_eq_exact(250, X(1), I(16))
    b.make_fun3(f_sum3, X(0), [])
    b.move(I(0), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "maps", "fold")
    b.is_eq_exact(250, X(0), I(272))
    b.deallocate(1)
    b.ret()

    b.label(59)
    b.func_info("grow_fold_test", 0)
    b.label(60)
    b.allocate(1, 0)
    b.move(I(32), X(0))
    b.move(lit_empty, X(1))
    b.call(2, 236)
    b.move(X(0), X(2))
    b.make_fun3(f_cons_kv_grow, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext(3, "maps", "fold")
    b.move(X(0), Y(0))
    b.move(I(0), X(1))
    b.call(2, 241)
    b.is_eq_exact(250, X(0), I(32))
    b.move(Y(0), X(0))
    b.move(I(0), X(1))
    b.call(2, 231)  # sum_kv_list(List, 0) -> 528
    b.is_eq_exact(250, X(0), I(528))
    b.deallocate(1)
    b.ret()

    # ------------------------------------------------------------------
    # Crash inside closure (must preserve {maps, HOF, Arity} in trace)
    # ------------------------------------------------------------------
    b.label(63)
    b.func_info("fun_crash_fold", 0)
    b.label(64)
    b.make_fun3(f_boom3, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_abc_123, X(2))
    b.call_ext(3, "maps", "fold")
    b.ret()

    b.label(67)
    b.func_info("fun_crash_map", 0)
    b.label(68)
    b.make_fun3(f_boom2, X(0), [])
    b.move(lit_abc_123, X(1))
    b.call_ext(2, "maps", "map")
    b.ret()

    b.label(71)
    b.func_info("fun_crash_filter", 0)
    b.label(72)
    b.make_fun3(f_boom2, X(0), [])
    b.move(lit_abc_123, X(1))
    b.call_ext(2, "maps", "filter")
    b.ret()

    # ------------------------------------------------------------------
    # Non-boolean predicate -> {{case_clause, Got}, [{maps, filter, 2} | ...]}
    # ------------------------------------------------------------------
    b.label(75)
    b.func_info("badfilter_case_clause", 0)
    b.label(76)
    b.make_fun3(f_bad_tup, X(0), [])
    b.move(lit_abc_123, X(1))
    b.call_ext(2, "maps", "filter")
    b.ret()

    b.label(79)
    b.func_info("badfilter_single_case_clause", 0)
    b.label(80)
    b.make_fun3(f_bad_42, X(0), [])
    b.move(lit_a5, X(1))
    b.call_ext(2, "maps", "filter")
    b.ret()

    # ------------------------------------------------------------------
    # {badmap, M} cases
    # ------------------------------------------------------------------
    b.label(83)
    b.func_info("badmap_fold", 0)
    b.label(84)
    b.make_fun3(f_sum3, X(0), [])
    b.move(I(0), X(1))
    b.move(I(123), X(2))
    b.call_ext(3, "maps", "fold")
    b.ret()

    b.label(87)
    b.func_info("badmap_map", 0)
    b.label(88)
    b.make_fun3(f_mul2, X(0), [])
    b.move(lit_12_list, X(1))
    b.call_ext(2, "maps", "map")
    b.ret()

    b.label(91)
    b.func_info("badmap_filter", 0)
    b.label(92)
    b.make_fun3(f_even2, X(0), [])
    b.move(b.A("not_a_map"), X(1))
    b.call_ext(2, "maps", "filter")
    b.ret()

    # ------------------------------------------------------------------
    # {badarg, Trace} cases
    # ------------------------------------------------------------------
    b.label(95)
    b.func_info("badarg_fold_nonfun", 0)
    b.label(96)
    b.move(I(99), X(0))
    b.move(I(0), X(1))
    b.move(lit_abc_123, X(2))
    b.call_ext(3, "maps", "fold")
    b.ret()

    b.label(99)
    b.func_info("badarg_fold_badarity", 0)
    b.label(100)
    b.make_fun3(f_mul2, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_abc_123, X(2))
    b.call_ext(3, "maps", "fold")
    b.ret()

    b.label(103)
    b.func_info("badarg_fold_badarity_empty", 0)
    b.label(104)
    b.make_fun3(f_mul2, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_empty, X(2))
    b.call_ext(3, "maps", "fold")
    b.ret()

    b.label(107)
    b.func_info("badarg_fold_nonfun_nonmap", 0)
    b.label(108)
    b.move(b.A("not_a_fun"), X(0))
    b.move(I(0), X(1))
    b.move(b.A("not_a_map"), X(2))
    b.call_ext(3, "maps", "fold")
    b.ret()

    b.label(111)
    b.func_info("badarg_map_nonfun", 0)
    b.label(112)
    b.move(I(99), X(0))
    b.move(lit_abc_123, X(1))
    b.call_ext(2, "maps", "map")
    b.ret()

    b.label(115)
    b.func_info("badarg_map_badarity", 0)
    b.label(116)
    b.make_fun3(f_sum3, X(0), [])
    b.move(lit_abc_123, X(1))
    b.call_ext(2, "maps", "map")
    b.ret()

    b.label(119)
    b.func_info("badarg_map_badarity_empty", 0)
    b.label(120)
    b.make_fun3(f_sum3, X(0), [])
    b.move(lit_empty, X(1))
    b.call_ext(2, "maps", "map")
    b.ret()

    b.label(123)
    b.func_info("badarg_filter_nonfun", 0)
    b.label(124)
    b.move(I(99), X(0))
    b.move(lit_abc_123, X(1))
    b.call_ext(2, "maps", "filter")
    b.ret()

    b.label(127)
    b.func_info("badarg_filter_badarity", 0)
    b.label(128)
    b.make_fun3(f_id1, X(0), [])
    b.move(lit_abc_123, X(1))
    b.call_ext(2, "maps", "filter")
    b.ret()

    b.label(131)
    b.func_info("badarg_filter_badarity_empty", 0)
    b.label(132)
    b.make_fun3(f_id1, X(0), [])
    b.move(lit_empty, X(1))
    b.call_ext(2, "maps", "filter")
    b.ret()

    # ------------------------------------------------------------------
    # allow_tail_call == 0 guard (invoked via gc_bif2/gc_bif3)
    # ------------------------------------------------------------------
    b.label(135)
    b.func_info("badarg_fold_nontail", 0)
    b.label(136)
    b.make_fun3(f_sum3, X(0), [])
    b.gc_bif3(0, 1, "maps", "fold", X(0), I(0), lit_abc_123, X(0))
    b.ret()

    b.label(139)
    b.func_info("badarg_map_nontail", 0)
    b.label(140)
    b.make_fun3(f_mul2, X(0), [])
    b.gc_bif2(0, 1, "maps", "map", X(0), lit_abc_123, X(0))
    b.ret()

    b.label(143)
    b.func_info("badarg_filter_nontail", 0)
    b.label(144)
    b.make_fun3(f_even2, X(0), [])
    b.gc_bif2(0, 1, "maps", "filter", X(0), lit_abc_123, X(0))
    b.ret()

    # ------------------------------------------------------------------
    # Unknown maps:* -> fail closed with cap_denied
    # ------------------------------------------------------------------
    b.label(147)
    b.func_info("maps_unknown_fold2", 0)
    b.label(148)
    b.make_fun3(f_mul2, X(0), [])
    b.move(lit_empty, X(1))
    b.call_ext(2, "maps", "fold")
    b.ret()

    b.label(151)
    b.func_info("maps_unknown_map3", 0)
    b.label(152)
    b.make_fun3(f_sum3, X(0), [])
    b.move(I(0), X(1))
    b.move(lit_empty, X(2))
    b.call_ext(3, "maps", "map")
    b.ret()

    b.label(155)
    b.func_info("maps_unknown_filter1", 0)
    b.label(156)
    b.move(lit_empty, X(0))
    b.call_ext(1, "maps", "filter")
    b.ret()

    # ------------------------------------------------------------------
    # Tight 3-page heap_limit test (live 16-tuples across 32 keys > 512 words)
    # ------------------------------------------------------------------
    b.label(159)
    b.func_info("maps_fold_heap_limit", 0)
    b.label(160)
    b.allocate(0, 0)
    b.move(I(32), X(0))
    b.move(lit_empty, X(1))
    b.call(2, 236)
    b.move(X(0), X(1))
    b.make_fun3(f_big_map, X(0), [])
    b.deallocate(0)
    b.call_ext_only(2, "maps", "map")

    # ------------------------------------------------------------------
    # Closures (labels 170..223)
    # ------------------------------------------------------------------
    # f_dec3(K, V, A) -> A * 10 + V
    b.label(170)
    b.func_info("f_dec3", 3)
    b.label(171)
    b.gc_bif2(250, 3, "erlang", "*", X(2), I(10), X(3))
    b.gc_bif2(250, 4, "erlang", "+", X(3), X(1), X(0))
    b.ret()

    # f_sum3(K, V, A) -> A + V
    b.label(172)
    b.func_info("f_sum3", 3)
    b.label(173)
    b.gc_bif2(250, 3, "erlang", "+", X(2), X(1), X(0))
    b.ret()

    # f_sum3_env(K, V, A, Bias) -> A + V + Bias
    b.label(174)
    b.func_info("f_sum3_env", 4)
    b.label(175)
    b.gc_bif2(250, 4, "erlang", "+", X(2), X(1), X(4))
    b.gc_bif2(250, 5, "erlang", "+", X(4), X(3), X(0))
    b.ret()

    # f_sum2_list(X, A) -> A + X
    b.label(176)
    b.func_info("f_sum2_list", 2)
    b.label(177)
    b.gc_bif2(250, 2, "erlang", "+", X(1), X(0), X(0))
    b.ret()

    # f_nested(K, ListVal, A, SumFun) -> lists:foldl(SumFun, A, ListVal)
    b.label(178)
    b.func_info("f_nested", 4)
    b.label(179)
    b.move(X(3), X(0))
    b.move(X(1), X(4))
    b.move(X(2), X(1))
    b.move(X(4), X(2))
    b.call_ext_only(3, "lists", "foldl")

    # f_cons_kv(K, V, A) -> [{K, V} | A]
    b.label(180)
    b.func_info("f_cons_kv", 3)
    b.label(181)
    b.test_heap(5, 3)
    b.put_tuple2(X(3), [X(0), X(1)])
    b.put_list(X(3), X(2), X(0))
    b.ret()

    # f_mul3(K, V) -> V * 3
    b.label(182)
    b.func_info("f_mul3", 2)
    b.label(183)
    b.gc_bif2(250, 2, "erlang", "*", X(1), I(3), X(0))
    b.ret()

    # f_add_env(K, V, Bias) -> V + Bias
    b.label(184)
    b.func_info("f_add_env", 3)
    b.label(185)
    b.gc_bif2(250, 3, "erlang", "+", X(1), X(2), X(0))
    b.ret()

    # f_tup2(K, V) -> {K, V * 2}
    b.label(186)
    b.func_info("f_tup2", 2)
    b.label(187)
    b.gc_bif2(250, 2, "erlang", "*", X(1), I(2), X(2))
    b.test_heap(3, 3)
    b.put_tuple2(X(0), [X(0), X(2)])
    b.ret()

    # f_mul2(K, V) -> V * 2
    b.label(188)
    b.func_info("f_mul2", 2)
    b.label(189)
    b.gc_bif2(250, 2, "erlang", "*", X(1), I(2), X(0))
    b.ret()

    # f_gt0(K, V) -> V > 0
    b.label(190)
    b.func_info("f_gt0", 2)
    b.label(191)
    b.bif2(250, "erlang", ">", X(1), I(0), X(0))
    b.ret()

    # f_gt100(K, V) -> V > 100
    b.label(192)
    b.func_info("f_gt100", 2)
    b.label(193)
    b.bif2(250, "erlang", ">", X(1), I(100), X(0))
    b.ret()

    # f_even2(K, V) -> V rem 2 =:= 0
    b.label(194)
    b.func_info("f_even2", 2)
    b.label(195)
    b.gc_bif2(250, 2, "erlang", "rem", X(1), I(2), X(2))
    b.bif2(250, "erlang", "=:=", X(2), I(0), X(0))
    b.ret()

    # f_ge_env(K, V, Min) -> V >= Min
    b.label(196)
    b.func_info("f_ge_env", 3)
    b.label(197)
    b.bif2(250, "erlang", ">=", X(1), X(2), X(0))
    b.ret()

    # f_key_b(K, V) -> K =:= b
    b.label(198)
    b.func_info("f_key_b", 2)
    b.label(199)
    b.bif2(250, "erlang", "=:=", X(0), b.A("b"), X(0))
    b.ret()

    # f_sq2(K, V) -> V * V
    b.label(200)
    b.func_info("f_sq2", 2)
    b.label(201)
    b.gc_bif2(250, 2, "erlang", "*", X(1), X(1), X(0))
    b.ret()

    # f_preempt(K, V, A, Self) -> burn(4), Self ! {m, K}, A + V
    b.label(202)
    b.func_info("f_preempt", 4)
    b.label(203)
    b.allocate(4, 4)
    b.move(X(0), Y(0))
    b.move(X(1), Y(1))
    b.move(X(2), Y(2))
    b.move(X(3), Y(3))
    b.move(I(4), X(0))
    b.call(1, 226)
    b.test_heap(3, 0)
    b.put_tuple2(X(1), [b.A("m"), Y(0)])
    b.move(Y(3), X(0))
    b.send()
    b.gc_bif2(250, 0, "erlang", "+", Y(2), Y(1), X(0))
    b.deallocate(4)
    b.ret()

    # f_grow_map(K, V) -> burn(20), {K, V * 2, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12} (forces GC + arena growth)
    b.label(204)
    b.func_info("f_grow_map", 2)
    b.label(205)
    b.allocate(2, 2)
    b.move(X(0), Y(0))
    b.move(X(1), Y(1))
    b.move(I(20), X(0))
    b.call(1, 226)
    b.gc_bif2(250, 0, "erlang", "*", Y(1), I(2), X(2))
    b.test_heap(15, 3)
    b.put_tuple2(X(0), [Y(0), X(2), I(1), I(2), I(3), I(4), I(5), I(6),
                        I(7), I(8), I(9), I(10), I(11), I(12)])
    b.deallocate(2)
    b.ret()

    # f_grow_flt(K, V) -> burn(20), V rem 2 =:= 0
    b.label(206)
    b.func_info("f_grow_flt", 2)
    b.label(207)
    b.allocate(1, 2)
    b.move(X(1), Y(0))
    b.move(I(20), X(0))
    b.call(1, 226)
    b.gc_bif2(250, 0, "erlang", "rem", Y(0), I(2), X(2))
    b.bif2(250, "erlang", "=:=", X(2), I(0), X(0))
    b.deallocate(1)
    b.ret()

    # f_boom3(K, 2, A) -> badmatch(2); (_, V, A) -> A + V
    b.label(208)
    b.func_info("f_boom3", 3)
    b.label(209)
    b.is_eq_exact(210, X(1), I(2))
    b.badmatch(X(1))
    b.label(210)
    b.gc_bif2(250, 3, "erlang", "+", X(2), X(1), X(0))
    b.ret()

    # f_boom2(K, 2) -> badmatch(2); (_, V) -> true (works for both map and filter)
    b.label(211)
    b.func_info("f_boom2", 2)
    b.label(212)
    b.is_eq_exact(213, X(1), I(2))
    b.badmatch(X(1))
    b.label(213)
    b.move(b.A("true"), X(0))
    b.ret()

    # f_bad_tup(K, V) -> {nope, 9}
    b.label(214)
    b.func_info("f_bad_tup", 2)
    b.label(215)
    b.move(lit_bad_tup, X(0))
    b.ret()

    # f_bad_42(K, V) -> 42
    b.label(216)
    b.func_info("f_bad_42", 2)
    b.label(217)
    b.move(I(42), X(0))
    b.ret()

    # f_id1(X) -> X
    b.label(218)
    b.func_info("f_id1", 1)
    b.label(219)
    b.ret()

    # f_big_map(K, V) -> 16-tuple (17 words * 32 live entries > 512w on 3p)
    b.label(220)
    b.func_info("f_big_map", 2)
    b.label(221)
    b.test_heap(17, 2)
    b.put_tuple2(X(0), [X(0), X(1), I(1), I(2), I(3), I(4), I(5), I(6),
                        I(7), I(8), I(9), I(10), I(11), I(12), I(13), I(14)])
    b.ret()

    # f_cons_kv_grow(K, V, A) -> burn(20), [{K, V} | A]
    b.label(222)
    b.func_info("f_cons_kv_grow", 3)
    b.label(223)
    b.allocate(3, 3)
    b.move(X(0), Y(0))
    b.move(X(1), Y(1))
    b.move(X(2), Y(2))
    b.move(I(20), X(0))
    b.call(1, 226)
    b.test_heap(5, 0)
    b.put_tuple2(X(0), [Y(0), Y(1)])
    b.put_list(X(0), Y(2), X(0))
    b.deallocate(3)
    b.ret()

    # ------------------------------------------------------------------
    # Helpers
    # ------------------------------------------------------------------
    # burn(N) -> allocates N 4-tuples to trigger GC / arena growth / reductions
    b.label(225)
    b.func_info("burn", 1)
    b.label(226)
    b.is_eq_exact(227, X(0), I(0))
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(227)
    b.test_heap(5, 1)
    b.put_tuple2(X(1), [X(0), I(1), I(2), I(3)])
    b.gc_bif2(250, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 226)

    # sum_kv_list([{_K, V} | Rest], Acc) -> Acc
    b.label(230)
    b.func_info("sum_kv_list", 2)
    b.label(231)
    b.is_nil(232, X(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(232)
    b.get_list(X(0), X(2), X(0))
    b.is_tuple(250, X(2))
    b.test_arity(250, X(2), 2)
    b.get_tuple_element(X(2), 1, X(3))
    b.gc_bif2(250, 4, "erlang", "+", X(1), X(3), X(1))
    b.call_only(2, 231)

    # build_int_map(N, Acc) -> #{1 => 1, ..., N => N} merged into Acc
    b.label(235)
    b.func_info("build_int_map", 2)
    b.label(236)
    b.is_eq_exact(237, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(237)
    b.allocate(1, 2)
    b.move(X(0), Y(0))
    b.move(X(1), X(2))
    b.move(Y(0), X(1))
    b.call_ext(3, "maps", "put")
    b.move(X(0), X(1))
    b.gc_bif2(250, 2, "erlang", "-", Y(0), I(1), X(0))
    b.deallocate(1)
    b.call_only(2, 236)

    # list_len(List, Acc) -> length
    b.label(240)
    b.func_info("list_len", 2)
    b.label(241)
    b.is_nil(242, X(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(242)
    b.get_list(X(0), X(2), X(0))
    b.gc_bif2(250, 2, "erlang", "+", X(1), I(1), X(1))
    b.call_only(2, 241)

    # Assert trap
    b.label(250)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w15_hof_extra() -> bytes:
    """Wave 15: erlang:length/1 + lists:{flatmap/2,partition/2} + maps:{foreach/2,filtermap/2}."""
    b = BeamBuilder("w15_hof_extra")

    # Compact exports (11 exports + 27 lambdas + 6 helpers = 44 <= BEAM_MAX_FUNCS=64)
    b.export("main", 0, 2)
    b.export("len_only", 1, 30)
    b.export("tail_case", 1, 32)
    b.export("preempt_main", 0, 42)
    b.export("grow_main", 0, 44)
    b.export("crash_case", 1, 46)
    b.export("cc_case", 1, 54)
    b.export("badarg_case", 1, 64)
    b.export("badmap_case", 1, 102)
    b.export("flatmap_heap_limit", 0, 106)
    b.export("unknown_case", 1, 108)

    # Literals (compact, well under BEAM_MAX_LIT_WORDS=128)
    lit_empty_map = b.lit({})
    lit_10_20_30 = b.lit([10, 20, 30])
    lit_1_to_5 = b.lit([1, 2, 3, 4, 5])
    lit_1_2_3 = b.lit([1, 2, 3])
    lit_1_to_4 = b.lit([1, 2, 3, 4])
    lit_10_20 = b.lit([10, 20])
    lit_nested_lists = b.lit([[1, 2], [], [3]])
    lit_part_mix = b.lit([5, 2, 7, 4, 9, 6, 1])
    lit_part_env = b.lit([3, 6, 4, 5, 1])
    lit_map_fe = b.lit({1: 10, 2: 20, 3: 30})
    lit_map_ab = b.lit({AtomRef("a"): 1, AtomRef("b"): 2})
    lit_map_a5 = b.lit({AtomRef("a"): 5})
    lit_map_abcd = b.lit({AtomRef("a"): 1, AtomRef("b"): 2, AtomRef("c"): 3, AtomRef("d"): 4})
    lit_bad_tup = b.lit((AtomRef("nope"), 9))
    lit_false_tup = b.lit((AtomRef("false"), 7))
    lit_true_tup3 = b.lit((AtomRef("true"), 1, 2))

    # Lambdas (FunT) - 27 entries (<= BEAM_MAX_FUNS=32)
    f_dup10 = b.fun_entry("f_dup10", 1, 121, 0)             # fun(X) -> [X, X*10]
    f_empty1 = b.fun_entry("f_empty1", 1, 123, 0)           # fun(_) -> []
    f_odd_pair = b.fun_entry("f_odd_pair", 1, 125, 0)       # fun(X) -> even?[]:[X,X+100]
    f_add_env1 = b.fun_entry("f_add_env1", 1, 128, 1)       # env: Off; [X+Off]
    f_mul2 = b.fun_entry("f_mul2", 1, 130, 0)               # fun(X) -> X*2
    f_nested_fm = b.fun_entry("f_nested_fm", 1, 132, 1)     # env: f_mul2; lists:map(F, X)
    f_even1 = b.fun_entry("f_even1", 1, 134, 0)             # fun(X) -> X rem 2 =:= 0
    f_gt0 = b.fun_entry("f_gt0", 1, 136, 0)                 # fun(X) -> X > 0
    f_gt10 = b.fun_entry("f_gt10", 1, 138, 0)               # fun(X) -> X > 10
    f_ge_env1 = b.fun_entry("f_ge_env1", 1, 140, 1)         # env: T; X >= T
    f_send_kv = b.fun_entry("f_send_kv", 2, 142, 1)         # env: Self; Self ! (K*100+V), ok
    f_boom2 = b.fun_entry("f_boom2", 2, 144, 0)             # fun(_, V) -> V==2 -> badmatch; ok
    f_false2 = b.fun_entry("f_false2", 2, 147, 0)           # fun(_, _) -> false
    f_fm_single = b.fun_entry("f_fm_single", 2, 149, 0)     # fun(_, V) -> {true, V*10}
    f_fm_mix = b.fun_entry("f_fm_mix", 2, 151, 1)           # env: Bias; 1->true,2->false,3->{true,3+Bias},_->{true,{tag,V}}
    f_bad42_1 = b.fun_entry("f_bad42_1", 1, 156, 0)         # fun(_) -> 42
    f_badtup_1 = b.fun_entry("f_badtup_1", 1, 158, 0)       # fun(_) -> {nope, 9}
    f_bad42_2 = b.fun_entry("f_bad42_2", 2, 160, 0)         # fun(_, _) -> 42
    f_badftup_2 = b.fun_entry("f_badftup_2", 2, 162, 0)     # fun(_, _) -> {false, 7}
    f_badt3_2 = b.fun_entry("f_badt3_2", 2, 164, 0)         # fun(_, _) -> {true, 1, 2}
    f_boom1 = b.fun_entry("f_boom1", 1, 166, 0)             # fun(2) -> badmatch; (X) -> [X]
    f_ret_int_on2 = b.fun_entry("f_ret_int_on2", 1, 169, 0) # fun(2) -> 42; (X) -> [X]
    f_ret_imp_on2 = b.fun_entry("f_ret_imp_on2", 1, 172, 0) # fun(2) -> [1|2]; (X) -> [X]
    f_grow_fm = b.fun_entry("f_grow_fm", 1, 175, 0)         # fun(X) -> [{tag,X,X},{tag,X,X+1}]
    f_grow_mfm = b.fun_entry("f_grow_mfm", 2, 177, 0)       # fun(K,V) -> even?{true,{k,K,V*2}}:false
    f_preempt_fm = b.fun_entry("f_preempt_fm", 1, 180, 0)   # fun(X) -> burn(5), [X]
    f_big_fm = b.fun_entry("f_big_fm", 1, 182, 0)           # fun(_) -> build_range(16, [])

    # === main/0 ===
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(4, 0)

    # 1. erlang:length/1
    b.move(NIL(), X(0))
    b.call_ext(1, "erlang", "length")
    b.is_eq_exact(220, X(0), I(0))
    b.move(X(0), Y(0))

    b.move(lit_10_20_30, X(0))
    b.call_ext(1, "erlang", "length")
    b.is_eq_exact(220, X(0), I(3))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    b.bif1(0, "erlang", "length", lit_1_to_5, X(0))
    b.is_eq_exact(220, X(0), I(5))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    # 2. lists:flatmap/2
    b.make_fun3(f_dup10, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "flatmap")
    b.is_nil(220, X(0))

    b.make_fun3(f_empty1, X(0), [])
    b.test_heap(2, 1)
    b.put_list(I(1), NIL(), X(1))
    b.call_ext(2, "lists", "flatmap")
    b.is_nil(220, X(0))

    b.make_fun3(f_dup10, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext(2, "lists", "flatmap")
    b.move(X(0), Y(1))
    b.call_ext(1, "erlang", "length")
    b.is_eq_exact(220, X(0), I(6))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.move(Y(1), X(0))
    b.move(I(1), X(1))
    b.move(I(0), X(2))
    b.call(3, 206)  # weighted sum of [1,10,2,20,3,30] == 302
    b.is_eq_exact(220, X(0), I(302))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    b.make_fun3(f_odd_pair, X(0), [])
    b.move(lit_1_to_4, X(1))
    b.call_ext(2, "lists", "flatmap")
    b.get_list(X(0), X(1), X(0))
    b.is_eq_exact(220, X(1), I(1))
    b.get_list(X(0), X(2), X(0))
    b.is_eq_exact(220, X(2), I(101))
    b.get_list(X(0), X(3), X(0))
    b.is_eq_exact(220, X(3), I(3))
    b.get_list(X(0), X(4), X(0))
    b.is_eq_exact(220, X(4), I(103))
    b.is_nil(220, X(0))
    b.gc_bif2(220, 0, "erlang", "+", Y(0), I(208), Y(0))

    b.make_fun3(f_add_env1, X(0), [I(7)])
    b.move(lit_10_20, X(1))
    b.call_ext(2, "lists", "flatmap")
    b.get_list(X(0), X(1), X(0))
    b.is_eq_exact(220, X(1), I(17))
    b.get_list(X(0), X(2), X(0))
    b.is_eq_exact(220, X(2), I(27))
    b.is_nil(220, X(0))
    b.gc_bif2(220, 0, "erlang", "+", Y(0), I(44), Y(0))

    b.make_fun3(f_mul2, X(1), [])
    b.make_fun3(f_nested_fm, X(0), [X(1)])
    b.move(lit_nested_lists, X(1))
    b.call_ext(2, "lists", "flatmap")
    b.get_list(X(0), X(1), X(0))
    b.is_eq_exact(220, X(1), I(2))
    b.get_list(X(0), X(2), X(0))
    b.is_eq_exact(220, X(2), I(4))
    b.get_list(X(0), X(3), X(0))
    b.is_eq_exact(220, X(3), I(6))
    b.is_nil(220, X(0))
    b.gc_bif2(220, 0, "erlang", "+", Y(0), I(12), Y(0))

    # 3. lists:partition/2
    b.make_fun3(f_even1, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "partition")
    b.is_tuple(220, X(0))
    b.test_arity(220, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_nil(220, X(1))
    b.is_nil(220, X(2))

    b.make_fun3(f_gt0, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext(2, "lists", "partition")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_nil(220, X(2))
    b.move(X(1), X(0))
    b.move(I(0), X(1))
    b.call(2, 201)
    b.is_eq_exact(220, X(0), I(6))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    b.make_fun3(f_gt10, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext(2, "lists", "partition")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_nil(220, X(1))
    b.move(X(2), X(0))
    b.move(I(0), X(1))
    b.call(2, 201)
    b.is_eq_exact(220, X(0), I(6))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    b.make_fun3(f_even1, X(0), [])
    b.move(lit_part_mix, X(1))
    b.call_ext(2, "lists", "partition")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, Y(1))
    b.move(X(1), X(0))
    b.move(I(1), X(1))
    b.move(I(0), X(2))
    b.call(3, 206)  # [2,4,6] weighted sum = 28
    b.is_eq_exact(220, X(0), I(28))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.move(Y(1), X(0))
    b.move(I(1), X(1))
    b.move(I(0), X(2))
    b.call(3, 206)  # [5,7,9,1] weighted sum = 50
    b.is_eq_exact(220, X(0), I(50))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    b.make_fun3(f_ge_env1, X(0), [I(5)])
    b.move(lit_part_env, X(1))
    b.call_ext(2, "lists", "partition")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, Y(1))
    b.move(X(1), X(0))
    b.move(I(0), X(1))
    b.call(2, 201)  # [6,5] sum = 11
    b.is_eq_exact(220, X(0), I(11))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.move(Y(1), X(0))
    b.move(I(0), X(1))
    b.call(2, 201)  # [3,4,1] sum = 8
    b.is_eq_exact(220, X(0), I(8))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    # 4. maps:foreach/2
    b.make_fun3(f_boom2, X(0), [])
    b.move(lit_empty_map, X(1))
    b.call_ext(2, "maps", "foreach")
    b.is_eq_exact(220, X(0), b.A("ok"))

    b.bif0("erlang", "self", Y(1))
    b.make_fun3(f_send_kv, X(0), [Y(1)])
    b.move(lit_map_fe, X(1))
    b.call_ext(2, "maps", "foreach")
    b.is_eq_exact(220, X(0), b.A("ok"))
    b.move(I(110), X(0))
    b.call(1, 216)
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.move(I(220), X(0))
    b.call(1, 216)
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.move(I(330), X(0))
    b.call(1, 216)
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    # 5. maps:filtermap/2
    b.make_fun3(f_boom2, X(0), [])
    b.move(lit_empty_map, X(1))
    b.call_ext(2, "maps", "filtermap")
    b.call_ext(1, "maps", "size")
    b.is_eq_exact(220, X(0), I(0))

    b.make_fun3(f_false2, X(0), [])
    b.move(lit_map_ab, X(1))
    b.call_ext(2, "maps", "filtermap")
    b.call_ext(1, "maps", "size")
    b.is_eq_exact(220, X(0), I(0))

    b.make_fun3(f_fm_single, X(0), [])
    b.move(lit_map_a5, X(1))
    b.call_ext(2, "maps", "filtermap")
    b.move(X(0), X(1))
    b.move(b.A("a"), X(0))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(220, X(0), I(50))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    b.make_fun3(f_fm_mix, X(0), [I(100)])
    b.move(lit_map_abcd, X(1))
    b.call_ext(2, "maps", "filtermap")
    b.call_ext(1, "maps", "to_list")
    # Expect [{a, 1}, {c, 103}, {d, {tag, 4}}]
    b.get_list(X(0), X(1), X(0))
    b.get_tuple_element(X(1), 0, X(2))
    b.get_tuple_element(X(1), 1, X(3))
    b.is_eq_exact(220, X(2), b.A("a"))
    b.is_eq_exact(220, X(3), I(1))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(3), Y(0))

    b.get_list(X(0), X(1), X(0))
    b.get_tuple_element(X(1), 0, X(2))
    b.get_tuple_element(X(1), 1, X(3))
    b.is_eq_exact(220, X(2), b.A("c"))
    b.is_eq_exact(220, X(3), I(103))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(3), Y(0))

    b.get_list(X(0), X(1), X(0))
    b.is_nil(220, X(0))
    b.get_tuple_element(X(1), 0, X(2))
    b.get_tuple_element(X(1), 1, X(3))
    b.is_eq_exact(220, X(2), b.A("d"))
    b.is_tuple(220, X(3))
    b.test_arity(220, X(3), 2)
    b.get_tuple_element(X(3), 0, X(4))
    b.get_tuple_element(X(3), 1, X(5))
    b.is_eq_exact(220, X(4), b.A("tag"))
    b.is_eq_exact(220, X(5), I(4))
    b.gc_bif2(220, 6, "erlang", "+", Y(0), X(5), X(1))

    # Return {ok, 1507}
    b.test_heap(3, 2)
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(4)
    b.ret()

    # === len_only/1 ===
    b.label(29)
    b.func_info("len_only", 1)
    b.label(30)
    b.call_ext_only(1, "erlang", "length")

    # === tail_case/1 (BEAM_CP_SENTINEL) ===
    b.label(31)
    b.func_info("tail_case", 1)
    b.label(32)
    b.select_val(X(0), 220, [(I(0), 33), (I(1), 34), (I(2), 36), (I(3), 38), (I(4), 40)])
    b.label(33)
    b.move(lit_1_to_5, X(0))
    b.call_ext_only(1, "erlang", "length")
    b.label(34)
    b.make_fun3(f_dup10, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "flatmap")
    b.label(36)
    b.make_fun3(f_even1, X(0), [])
    b.move(lit_1_to_4, X(1))
    b.call_ext_only(2, "lists", "partition")
    b.label(38)
    b.make_fun3(f_false2, X(0), [])
    b.move(lit_map_ab, X(1))
    b.call_ext_only(2, "maps", "foreach")
    b.label(40)
    b.make_fun3(f_fm_single, X(0), [])
    b.move(lit_map_a5, X(1))
    b.call_ext_only(2, "maps", "filtermap")

    # === preempt_main/0 ===
    b.label(41)
    b.func_info("preempt_main", 0)
    b.label(42)
    b.allocate(2, 0)
    b.move(I(10), X(0))
    b.move(NIL(), X(1))
    b.call(2, 223)  # [1..10]
    b.move(X(0), Y(1))
    b.make_fun3(f_preempt_fm, X(0), [])
    b.move(Y(1), X(1))
    b.call_ext(2, "lists", "flatmap")
    b.call_ext(1, "erlang", "length")
    b.is_eq_exact(220, X(0), I(10))

    b.make_fun3(f_even1, X(0), [])
    b.move(Y(1), X(1))
    b.call_ext(2, "lists", "partition")
    b.get_tuple_element(X(0), 0, X(0))
    b.call_ext(1, "erlang", "length")
    b.is_eq_exact(220, X(0), I(5))

    b.move(I(5), X(0))
    b.move(lit_empty_map, X(1))
    b.call(2, 227)  # #{1=>1..5=>5}
    b.move(X(0), Y(1))
    b.bif0("erlang", "self", Y(0))
    b.make_fun3(f_send_kv, X(0), [Y(0)])
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "foreach")
    b.is_eq_exact(220, X(0), b.A("ok"))

    b.make_fun3(f_grow_mfm, X(0), [])
    b.move(Y(1), X(1))
    b.call_ext(2, "maps", "filtermap")
    b.call_ext(1, "maps", "size")
    b.is_eq_exact(220, X(0), I(2))

    b.test_heap(3, 0)
    b.put_tuple2(X(0), [b.A("ok"), I(100)])
    b.deallocate(2)
    b.ret()

    # === grow_main/0 ===
    b.label(43)
    b.func_info("grow_main", 0)
    b.label(44)
    b.allocate(2, 0)
    b.move(I(40), X(0))
    b.move(NIL(), X(1))
    b.call(2, 223)  # [1..40]
    b.move(X(0), Y(1))

    b.make_fun3(f_grow_fm, X(0), [])
    b.move(Y(1), X(1))
    b.call_ext(2, "lists", "flatmap")
    b.call_ext(1, "erlang", "length")
    b.is_eq_exact(220, X(0), I(80))
    b.move(X(0), Y(0))

    b.make_fun3(f_even1, X(0), [])
    b.move(Y(1), X(1))
    b.call_ext(2, "lists", "partition")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, Y(1))
    b.move(X(1), X(0))
    b.call_ext(1, "erlang", "length")
    b.is_eq_exact(220, X(0), I(20))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))
    b.move(Y(1), X(0))
    b.call_ext(1, "erlang", "length")
    b.is_eq_exact(220, X(0), I(20))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), Y(0))

    b.move(I(32), X(0))
    b.move(lit_empty_map, X(1))
    b.call(2, 227)  # 32-pair map #{1=>1..32=>32}
    b.move(X(0), X(1))
    b.make_fun3(f_grow_mfm, X(0), [])
    b.call_ext(2, "maps", "filtermap")
    b.call_ext(1, "maps", "size")
    b.is_eq_exact(220, X(0), I(16))
    b.gc_bif2(220, 1, "erlang", "+", Y(0), X(0), X(1))

    b.test_heap(3, 2)
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(2)
    b.ret()

    # === crash_case/1 ===
    b.label(45)
    b.func_info("crash_case", 1)
    b.label(46)
    b.select_val(X(0), 220, [(I(0), 47), (I(1), 48), (I(2), 50), (I(3), 52)])
    b.label(47)
    b.make_fun3(f_boom1, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "flatmap")
    b.label(48)
    b.make_fun3(f_boom1, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "partition")
    b.label(50)
    b.make_fun3(f_boom2, X(0), [])
    b.move(lit_map_ab, X(1))
    b.call_ext_only(2, "maps", "foreach")
    b.label(52)
    b.make_fun3(f_boom2, X(0), [])
    b.move(lit_map_ab, X(1))
    b.call_ext_only(2, "maps", "filtermap")

    # === cc_case/1 ===
    b.label(53)
    b.func_info("cc_case", 1)
    b.label(54)
    b.select_val(X(0), 220, [(I(0), 55), (I(1), 56), (I(2), 58), (I(3), 60), (I(4), 62)])
    b.label(55)
    b.make_fun3(f_bad42_1, X(0), [])
    b.test_heap(2, 1)
    b.put_list(I(1), NIL(), X(1))
    b.call_ext_only(2, "lists", "partition")
    b.label(56)
    b.make_fun3(f_badtup_1, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "partition")
    b.label(58)
    b.make_fun3(f_bad42_2, X(0), [])
    b.move(lit_map_a5, X(1))
    b.call_ext_only(2, "maps", "filtermap")
    b.label(60)
    b.make_fun3(f_badftup_2, X(0), [])
    b.move(lit_map_ab, X(1))
    b.call_ext_only(2, "maps", "filtermap")
    b.label(62)
    b.make_fun3(f_badt3_2, X(0), [])
    b.move(lit_map_ab, X(1))
    b.call_ext_only(2, "maps", "filtermap")

    # === badarg_case/1 ===
    b.label(63)
    b.func_info("badarg_case", 1)
    b.label(64)
    b.select_val(X(0), 220, [
        (I(0), 65), (I(1), 66), (I(2), 68),
        (I(3), 70), (I(4), 72),
        (I(5), 74), (I(6), 76), (I(7), 78), (I(8), 80),
        (I(9), 82), (I(10), 84), (I(11), 86), (I(12), 88),
        (I(13), 90), (I(14), 92), (I(15), 94),
        (I(16), 96), (I(17), 98), (I(18), 100),
    ])
    b.label(65)
    b.move(I(42), X(0))
    b.call_ext_only(1, "erlang", "length")
    b.label(66)
    b.test_heap(2, 0)
    b.put_list(I(1), I(2), X(0))
    b.call_ext_only(1, "erlang", "length")
    b.label(68)
    b.bif1(0, "erlang", "length", I(42), X(0))
    b.ret()
    b.label(70)
    b.make_fun3(f_ret_int_on2, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "flatmap")
    b.label(72)
    b.make_fun3(f_ret_imp_on2, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "flatmap")
    b.label(74)
    b.make_fun3(f_dup10, X(0), [])
    b.test_heap(2, 1)
    b.put_list(I(1), I(2), X(1))
    b.call_ext_only(2, "lists", "flatmap")
    b.label(76)
    b.move(I(99), X(0))
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "flatmap")
    b.label(78)
    b.make_fun3(f_boom2, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "flatmap")
    b.label(80)
    b.make_fun3(f_dup10, X(0), [])
    b.bif2(0, "lists", "flatmap", X(0), lit_1_2_3, X(0))
    b.ret()
    b.label(82)
    b.make_fun3(f_even1, X(0), [])
    b.test_heap(2, 1)
    b.put_list(I(1), I(2), X(1))
    b.call_ext_only(2, "lists", "partition")
    b.label(84)
    b.move(I(99), X(0))
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "partition")
    b.label(86)
    b.make_fun3(f_boom2, X(0), [])
    b.move(lit_1_2_3, X(1))
    b.call_ext_only(2, "lists", "partition")
    b.label(88)
    b.make_fun3(f_even1, X(0), [])
    b.bif2(0, "lists", "partition", X(0), lit_1_2_3, X(0))
    b.ret()
    b.label(90)
    b.move(I(99), X(0))
    b.move(lit_map_ab, X(1))
    b.call_ext_only(2, "maps", "foreach")
    b.label(92)
    b.make_fun3(f_dup10, X(0), [])
    b.move(lit_map_ab, X(1))
    b.call_ext_only(2, "maps", "foreach")
    b.label(94)
    b.make_fun3(f_false2, X(0), [])
    b.bif2(0, "maps", "foreach", X(0), lit_map_ab, X(0))
    b.ret()
    b.label(96)
    b.move(I(99), X(0))
    b.move(lit_map_ab, X(1))
    b.call_ext_only(2, "maps", "filtermap")
    b.label(98)
    b.make_fun3(f_dup10, X(0), [])
    b.move(lit_map_ab, X(1))
    b.call_ext_only(2, "maps", "filtermap")
    b.label(100)
    b.make_fun3(f_fm_single, X(0), [])
    b.bif2(0, "maps", "filtermap", X(0), lit_map_ab, X(0))
    b.ret()

    # === badmap_case/1 ===
    b.label(101)
    b.func_info("badmap_case", 1)
    b.label(102)
    b.select_val(X(0), 220, [(I(0), 103), (I(1), 104)])
    b.label(103)
    b.make_fun3(f_false2, X(0), [])
    b.move(I(77), X(1))
    b.call_ext_only(2, "maps", "foreach")
    b.label(104)
    b.make_fun3(f_fm_single, X(0), [])
    b.move(I(77), X(1))
    b.call_ext_only(2, "maps", "filtermap")

    # === flatmap_heap_limit/0 ===
    b.label(105)
    b.func_info("flatmap_heap_limit", 0)
    b.label(106)
    b.allocate(0, 0)
    b.move(I(20), X(0))
    b.move(NIL(), X(1))
    b.call(2, 223)  # [1..20]
    b.move(X(0), X(1))
    b.make_fun3(f_big_fm, X(0), [])
    b.call_ext_last(2, "lists", "flatmap", 0)

    # === unknown_case/1 (fail closed with cap_denied) ===
    b.label(107)
    b.func_info("unknown_case", 1)
    b.label(108)
    b.select_val(X(0), 220, [(I(0), 109), (I(1), 110), (I(2), 112), (I(3), 114), (I(4), 116), (I(5), 118)])
    b.label(109)
    b.call_ext_only(0, "erlang", "length")
    b.label(110)
    b.move(NIL(), X(0))
    b.move(I(0), X(1))
    b.call_ext_only(2, "erlang", "length")
    b.label(112)
    b.make_fun3(f_dup10, X(0), [])
    b.move(NIL(), X(1))
    b.move(NIL(), X(2))
    b.call_ext_only(3, "lists", "flatmap")
    b.label(114)
    b.move(NIL(), X(0))
    b.call_ext_only(1, "lists", "partition")
    b.label(116)
    b.move(lit_empty_map, X(0))
    b.call_ext_only(1, "maps", "foreach")
    b.label(118)
    b.make_fun3(f_fm_single, X(0), [])
    b.move(lit_empty_map, X(1))
    b.move(I(0), X(2))
    b.call_ext_only(3, "maps", "filtermap")

    # === Lambda bodies ===
    b.label(120)
    b.func_info("f_dup10", 1)
    b.label(121)
    b.gc_bif2(220, 1, "erlang", "*", X(0), I(10), X(1))
    b.test_heap(4, 2)
    b.put_list(X(1), NIL(), X(1))
    b.put_list(X(0), X(1), X(0))
    b.ret()

    b.label(122)
    b.func_info("f_empty1", 1)
    b.label(123)
    b.move(NIL(), X(0))
    b.ret()

    b.label(124)
    b.func_info("f_odd_pair", 1)
    b.label(125)
    b.gc_bif2(220, 1, "erlang", "rem", X(0), I(2), X(1))
    b.is_eq_exact(126, X(1), I(0))
    b.move(NIL(), X(0))
    b.ret()
    b.label(126)
    b.gc_bif2(220, 1, "erlang", "+", X(0), I(100), X(1))
    b.test_heap(4, 2)
    b.put_list(X(1), NIL(), X(1))
    b.put_list(X(0), X(1), X(0))
    b.ret()

    b.label(127)
    b.func_info("f_add_env1", 2)
    b.label(128)
    b.gc_bif2(220, 2, "erlang", "+", X(0), X(1), X(1))
    b.test_heap(2, 2)
    b.put_list(X(1), NIL(), X(0))
    b.ret()

    b.label(129)
    b.func_info("f_mul2", 1)
    b.label(130)
    b.gc_bif2(220, 1, "erlang", "*", X(0), I(2), X(0))
    b.ret()

    b.label(131)
    b.func_info("f_nested_fm", 2)
    b.label(132)
    b.swap(X(0), X(1))
    b.call_ext_only(2, "lists", "map")

    b.label(133)
    b.func_info("f_even1", 1)
    b.label(134)
    b.gc_bif2(220, 1, "erlang", "rem", X(0), I(2), X(1))
    b.bif2(0, "erlang", "=:=", X(1), I(0), X(0))
    b.ret()

    b.label(135)
    b.func_info("f_gt0", 1)
    b.label(136)
    b.bif2(0, "erlang", ">", X(0), I(0), X(0))
    b.ret()

    b.label(137)
    b.func_info("f_gt10", 1)
    b.label(138)
    b.bif2(0, "erlang", ">", X(0), I(10), X(0))
    b.ret()

    b.label(139)
    b.func_info("f_ge_env1", 2)
    b.label(140)
    b.bif2(0, "erlang", ">=", X(0), X(1), X(0))
    b.ret()

    b.label(141)
    b.func_info("f_send_kv", 3)
    b.label(142)
    b.gc_bif2(220, 3, "erlang", "*", X(0), I(100), X(0))
    b.gc_bif2(220, 3, "erlang", "+", X(0), X(1), X(1))
    b.move(X(2), X(0))
    b.send()
    b.move(b.A("ok"), X(0))
    b.ret()

    b.label(143)
    b.func_info("f_boom2", 2)
    b.label(144)
    b.is_ne_exact(145, X(1), I(2))
    b.badmatch(X(1))
    b.label(145)
    b.move(b.A("ok"), X(0))
    b.ret()

    b.label(146)
    b.func_info("f_false2", 2)
    b.label(147)
    b.move(b.A("false"), X(0))
    b.ret()

    b.label(148)
    b.func_info("f_fm_single", 2)
    b.label(149)
    b.gc_bif2(220, 2, "erlang", "*", X(1), I(10), X(1))
    b.test_heap(3, 2)
    b.put_tuple2(X(0), [b.A("true"), X(1)])
    b.ret()

    b.label(150)
    b.func_info("f_fm_mix", 3)
    b.label(151)
    b.is_eq_exact(152, X(1), I(1))
    b.move(b.A("true"), X(0))
    b.ret()
    b.label(152)
    b.is_eq_exact(153, X(1), I(2))
    b.move(b.A("false"), X(0))
    b.ret()
    b.label(153)
    b.is_eq_exact(154, X(1), I(3))
    b.gc_bif2(220, 3, "erlang", "+", X(1), X(2), X(1))
    b.test_heap(3, 2)
    b.put_tuple2(X(0), [b.A("true"), X(1)])
    b.ret()
    b.label(154)
    b.test_heap(6, 2)
    b.put_tuple2(X(2), [b.A("tag"), X(1)])
    b.put_tuple2(X(0), [b.A("true"), X(2)])
    b.ret()

    b.label(155)
    b.func_info("f_bad42_1", 1)
    b.label(156)
    b.move(I(42), X(0))
    b.ret()

    b.label(157)
    b.func_info("f_badtup_1", 1)
    b.label(158)
    b.move(lit_bad_tup, X(0))
    b.ret()

    b.label(159)
    b.func_info("f_bad42_2", 2)
    b.label(160)
    b.move(I(42), X(0))
    b.ret()

    b.label(161)
    b.func_info("f_badftup_2", 2)
    b.label(162)
    b.move(lit_false_tup, X(0))
    b.ret()

    b.label(163)
    b.func_info("f_badt3_2", 2)
    b.label(164)
    b.move(lit_true_tup3, X(0))
    b.ret()

    b.label(165)
    b.func_info("f_boom1", 1)
    b.label(166)
    b.is_ne_exact(167, X(0), I(2))
    b.badmatch(X(0))
    b.label(167)
    b.test_heap(2, 1)
    b.put_list(X(0), NIL(), X(0))
    b.ret()

    b.label(168)
    b.func_info("f_ret_int_on2", 1)
    b.label(169)
    b.is_ne_exact(170, X(0), I(2))
    b.move(I(42), X(0))
    b.ret()
    b.label(170)
    b.test_heap(2, 1)
    b.put_list(X(0), NIL(), X(0))
    b.ret()

    b.label(171)
    b.func_info("f_ret_imp_on2", 1)
    b.label(172)
    b.is_ne_exact(173, X(0), I(2))
    b.test_heap(2, 0)
    b.put_list(I(1), I(2), X(0))
    b.ret()
    b.label(173)
    b.test_heap(2, 1)
    b.put_list(X(0), NIL(), X(0))
    b.ret()

    b.label(174)
    b.func_info("f_grow_fm", 1)
    b.label(175)
    b.gc_bif2(220, 1, "erlang", "+", X(0), I(1), X(1))
    b.test_heap(12, 2)
    b.put_tuple2(X(2), [b.A("tag"), X(0), X(0)])
    b.put_tuple2(X(3), [b.A("tag"), X(0), X(1)])
    b.put_list(X(3), NIL(), X(4))
    b.put_list(X(2), X(4), X(0))
    b.ret()

    b.label(176)
    b.func_info("f_grow_mfm", 2)
    b.label(177)
    b.gc_bif2(220, 2, "erlang", "rem", X(1), I(2), X(2))
    b.is_eq_exact(178, X(2), I(0))
    b.gc_bif2(220, 2, "erlang", "*", X(1), I(2), X(2))
    b.test_heap(7, 3)
    b.put_tuple2(X(3), [b.A("k"), X(0), X(2)])
    b.put_tuple2(X(0), [b.A("true"), X(3)])
    b.ret()
    b.label(178)
    b.move(b.A("false"), X(0))
    b.ret()

    b.label(179)
    b.func_info("f_preempt_fm", 1)
    b.label(180)
    b.allocate(1, 1)
    b.move(X(0), Y(0))
    b.move(I(5), X(0))
    b.call(1, 211)
    b.test_heap(2, 0)
    b.put_list(Y(0), NIL(), X(0))
    b.deallocate(1)
    b.ret()

    b.label(181)
    b.func_info("f_big_fm", 1)
    b.label(182)
    b.move(I(16), X(0))
    b.move(NIL(), X(1))
    b.call_only(2, 223)

    # === Helpers ===
    b.label(200)
    b.func_info("list_sum", 2)
    b.label(201)
    b.is_nil(202, X(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(202)
    b.get_list(X(0), X(2), X(0))
    b.gc_bif2(220, 3, "erlang", "+", X(1), X(2), X(1))
    b.call_only(2, 201)

    b.label(205)
    b.func_info("list_weighted", 3)
    b.label(206)
    b.is_nil(207, X(0))
    b.move(X(2), X(0))
    b.ret()
    b.label(207)
    b.get_list(X(0), X(3), X(0))
    b.gc_bif2(220, 4, "erlang", "*", X(3), X(1), X(3))
    b.gc_bif2(220, 4, "erlang", "+", X(2), X(3), X(2))
    b.gc_bif2(220, 3, "erlang", "+", X(1), I(1), X(1))
    b.call_only(3, 206)

    b.label(210)
    b.func_info("burn", 1)
    b.label(211)
    b.is_eq_exact(212, X(0), I(0))
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(212)
    b.gc_bif2(220, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 211)

    b.label(215)
    b.func_info("expect_recv", 1)
    b.label(216)
    b.loop_rec(217, X(1))
    b.remove_message()
    b.is_eq_exact(220, X(1), X(0))
    b.ret()
    b.label(217)
    b.wait(216)

    # build_range(N, Acc) -> [1..N]
    b.label(222)
    b.func_info("build_range", 2)
    b.label(223)
    b.is_eq_exact(224, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(224)
    b.test_heap(2, 2)
    b.put_list(X(0), X(1), X(1))
    b.gc_bif2(220, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 223)

    # build_map(N, Acc) -> #{1=>1..N=>N}
    b.label(226)
    b.func_info("build_map", 2)
    b.label(227)
    b.is_eq_exact(228, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(228)
    b.put_map_assoc(0, X(1), X(1), 2, [(X(0), X(0))])
    b.gc_bif2(220, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 227)

    # Assert trap
    b.label(220)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w16_lists_more() -> bytes:
    """Wave 16: lists:{zip/2,unzip/1,takewhile/2,dropwhile/2} + multi-asset config.txt."""
    b = BeamBuilder("w16_lists_more")

    # Compact exports (11 exports + 14 lambdas + 9 helpers = 34 <= BEAM_MAX_FUNCS=64)
    b.export("main", 0, 2)
    b.export("multi_asset", 0, 4)
    b.export("tail_case", 1, 10)
    b.export("preempt_main", 0, 20)
    b.export("grow_main", 0, 22)
    b.export("crash_case", 1, 24)
    b.export("cc_case", 1, 30)
    b.export("badarg_case", 1, 40)
    b.export("heap_limit_case", 1, 96)
    b.export("unknown_case", 1, 102)
    b.export("gc_takewhile_env", 0, 114)
    b.export("cycle_case", 2, 74)

    # Literals (compact, well under BEAM_MAX_LIT_WORDS=128)
    lit_123 = b.lit([1, 2, 3])
    lit_102030 = b.lit([10, 20, 30])
    lit_45 = b.lit([4, 5])
    lit_4050 = b.lit([40, 50])
    lit_1 = b.lit([1])
    lit_10 = b.lit([10])
    lit_12 = b.lit([1, 2])
    lit_pairs_123 = b.lit([(1, 10), (2, 20), (3, 30)])
    lit_tw_mix = b.lit([1, 2, 3, 4, 1, 2])
    lit_tw_env = b.lit([2, 4, 6, 3, 1])
    lit_tw_skip = b.lit([1, 2, 3, 99])
    lit_tw_send = b.lit([1, 2, 5, 6, 7])
    lit_nested = b.lit([[1, 2, 9], [1, 8, 2]])
    lit_bad_tup = b.lit((AtomRef("nope"), 9))
    lit_empty_map = b.lit({})
    lit_hello_hash = b.lit(PAL_TEST_HELLO_SHA256_PREFIX)
    lit_config_hash = b.lit(PAL_TEST_CONFIG_SHA256_PREFIX)
    lit_hello_bytes = b.lit(PAL_TEST_HELLO_BYTES)
    lit_cfg_c1 = b.lit(b"rbt-pal-w2")
    lit_cfg_c2 = b.lit(b"-config")
    lit_cfg_p3 = b.lit(b"rbt")
    lit_empty_bin = b.lit(b"")

    # Lambdas (FunT) - 14 entries (<= BEAM_MAX_FUNS=32)
    f_lt4 = b.fun_entry("f_lt4", 1, 121, 0)             # fun(X) -> X < 4
    f_lt10 = b.fun_entry("f_lt10", 1, 123, 0)           # fun(X) -> X < 10
    f_lt0 = b.fun_entry("f_lt0", 1, 125, 0)             # fun(X) -> X < 0
    f_lt_env = b.fun_entry("f_lt_env", 1, 127, 1)       # env: Limit; X < Limit
    f_skip99 = b.fun_entry("f_skip99", 1, 129, 0)       # fun(99) -> badmatch; (X) -> X < 3
    f_send_lt5 = b.fun_entry("f_send_lt5", 1, 132, 1)   # env: Self; Self ! X, X < 5
    f_nested_tw = b.fun_entry("f_nested_tw", 1, 134, 1) # env: f_lt4; lists:takewhile(F, X)
    f_boom = b.fun_entry("f_boom", 1, 136, 0)           # fun(2) -> badmatch; (X) -> true
    f_bad42 = b.fun_entry("f_bad42", 1, 139, 0)         # fun(_) -> 42
    f_badtup = b.fun_entry("f_badtup", 1, 141, 0)       # fun(_) -> {nope, 9}
    f_preempt = b.fun_entry("f_preempt", 1, 143, 0)     # fun(X) -> burn(5), X =< 15
    f_gt_env = b.fun_entry("f_gt_env", 1, 145, 1)       # env: {Lim, _}; churn(6), X < Lim
    f_lt_env50 = b.fun_entry("f_lt_env50", 1, 147, 0)   # fun(X) -> X =< 50
    f_two_arg = b.fun_entry("f_two_arg", 2, 149, 0)     # fun(X, Y) -> X + Y

    # === main/0 -> {ok, Score} ===
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(5, 0)

    # 1. lists:zip/2 empty, single, multi, bif2, boxed
    b.move(NIL(), X(0))
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "zip")
    b.is_nil(220, X(0))

    b.move(lit_1, X(0))
    b.move(lit_10, X(1))
    b.call_ext(2, "lists", "zip")
    b.get_list(X(0), X(1), X(2))
    b.is_nil(220, X(2))
    b.get_tuple_element(X(1), 0, X(3))
    b.get_tuple_element(X(1), 1, X(4))
    b.is_eq_exact(220, X(3), I(1))
    b.is_eq_exact(220, X(4), I(10))
    b.gc_bif2(220, 0, "erlang", "+", X(3), X(4), Y(0))  # Y0 = 11

    b.move(lit_123, X(0))
    b.move(lit_102030, X(1))
    b.call_ext(2, "lists", "zip")
    b.move(X(0), Y(1))                                  # save [{1,10},{2,20},{3,30}]
    b.call(1, 201)                                      # sum_pairs -> 1+10+2+20+3+30 = 66
    b.is_eq_exact(220, X(0), I(66))
    b.gc_bif2(220, 2, "erlang", "+", Y(0), X(0), Y(0))  # Y0 = 77

    b.bif2(0, "lists", "zip", lit_45, lit_4050, X(0))
    b.call(1, 201)                                      # 4+40+5+50 = 99
    b.is_eq_exact(220, X(0), I(99))
    b.gc_bif2(220, 2, "erlang", "+", Y(0), X(0), Y(0))  # Y0 = 176

    # Boxed elements in zip & unzip round-trip
    b.test_heap(8, 0)
    b.put_list(lit_1, NIL(), X(2))
    b.put_list(lit_empty_map, X(2), X(0))               # [#{}, [1]]
    b.put_list(lit_10, NIL(), X(2))
    b.put_list(lit_bad_tup, X(2), X(1))                 # [{nope,9}, [10]]
    b.move(X(0), Y(2))
    b.move(X(1), Y(3))
    b.call_ext(2, "lists", "zip")
    b.call_ext(1, "lists", "unzip")
    b.is_tuple(220, X(0))
    b.test_arity(220, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(220, X(1), Y(2))
    b.is_eq_exact(220, X(2), Y(3))

    # 2. lists:unzip/1 empty, single, multi, round-trip
    b.move(NIL(), X(0))
    b.call_ext(1, "lists", "unzip")
    b.is_tuple(220, X(0))
    b.test_arity(220, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_nil(220, X(1))
    b.is_nil(220, X(2))

    b.move(Y(1), X(0))                                  # [{1,10},{2,20},{3,30}]
    b.call_ext(1, "lists", "unzip")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(220, X(1), lit_123)
    b.is_eq_exact(220, X(2), lit_102030)
    b.move(X(2), X(0))
    b.move(I(0), X(1))
    b.call(2, 207)                                      # sum_list([10,20,30]) = 60
    b.gc_bif2(220, 2, "erlang", "+", Y(0), X(0), Y(0))  # Y0 = 236

    b.move(lit_pairs_123, X(0))
    b.call_ext(1, "lists", "unzip")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(220, X(1), lit_123)
    b.is_eq_exact(220, X(2), lit_102030)

    # 3. lists:takewhile/2 empty, all, none, prefix, env, skip-crash, FIFO send-count, nested
    b.make_fun3(f_lt4, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "takewhile")
    b.is_nil(220, X(0))

    b.make_fun3(f_lt10, X(0), [])
    b.move(lit_123, X(1))
    b.call_ext(2, "lists", "takewhile")
    b.is_eq_exact(220, X(0), lit_123)

    b.make_fun3(f_lt0, X(0), [])
    b.move(lit_123, X(1))
    b.call_ext(2, "lists", "takewhile")
    b.is_nil(220, X(0))

    b.make_fun3(f_lt4, X(0), [])
    b.move(lit_tw_mix, X(1))
    b.call_ext(2, "lists", "takewhile")                 # [1, 2, 3]
    b.is_eq_exact(220, X(0), lit_123)
    b.move(I(0), X(1))
    b.call(2, 207)                                      # 6
    b.gc_bif2(220, 2, "erlang", "+", Y(0), X(0), Y(0))  # Y0 = 242

    b.make_fun3(f_lt_env, X(0), [I(6)])
    b.move(lit_tw_env, X(1))
    b.call_ext(2, "lists", "takewhile")                 # [2, 4]
    b.move(I(0), X(1))
    b.call(2, 207)                                      # 6
    b.is_eq_exact(220, X(0), I(6))
    b.gc_bif2(220, 2, "erlang", "+", Y(0), X(0), Y(0))  # Y0 = 248

    b.make_fun3(f_skip99, X(0), [])
    b.move(lit_tw_skip, X(1))
    b.call_ext(2, "lists", "takewhile")                 # [1, 2] (never hits 99)
    b.is_eq_exact(220, X(0), lit_12)

    # Short-circuit FIFO mailbox check for takewhile: expects 1, 2, 5 then empty
    b.bif0("erlang", "self", X(2))
    b.make_fun3(f_send_lt5, X(0), [X(2)])
    b.move(lit_tw_send, X(1))
    b.call_ext(2, "lists", "takewhile")                 # [1, 2]
    b.is_eq_exact(220, X(0), lit_12)
    b.move(I(1), X(0)); b.call(1, 223)
    b.move(I(2), X(0)); b.call(1, 223)
    b.move(I(5), X(0)); b.call(1, 223)
    b.call(0, 226)                                      # assert mailbox empty
    b.gc_bif2(220, 2, "erlang", "+", Y(0), I(8), Y(0))  # Y0 = 256

    # Nested takewhile inside lists:map: [[1,2],[1]]
    b.make_fun3(f_lt4, X(2), [])
    b.make_fun3(f_nested_tw, X(0), [X(2)])
    b.move(lit_nested, X(1))
    b.call_ext(2, "lists", "map")
    b.get_list(X(0), X(1), X(2))
    b.get_list(X(2), X(3), X(4))
    b.is_nil(220, X(4))
    b.is_eq_exact(220, X(1), lit_12)
    b.is_eq_exact(220, X(3), lit_1)

    # 4. lists:dropwhile/2 empty, all, none, prefix, env, skip-crash, FIFO send-count
    b.make_fun3(f_lt4, X(0), [])
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "dropwhile")
    b.is_nil(220, X(0))

    b.make_fun3(f_lt10, X(0), [])
    b.move(lit_123, X(1))
    b.call_ext(2, "lists", "dropwhile")
    b.is_nil(220, X(0))

    b.make_fun3(f_lt0, X(0), [])
    b.move(lit_123, X(1))
    b.call_ext(2, "lists", "dropwhile")
    b.is_eq_exact(220, X(0), lit_123)

    b.make_fun3(f_lt4, X(0), [])
    b.move(lit_tw_mix, X(1))
    b.call_ext(2, "lists", "dropwhile")                 # [4, 1, 2]
    b.move(I(0), X(1))
    b.call(2, 207)                                      # 7
    b.is_eq_exact(220, X(0), I(7))
    b.gc_bif2(220, 2, "erlang", "+", Y(0), X(0), Y(0))  # Y0 = 263

    b.make_fun3(f_lt_env, X(0), [I(6)])
    b.move(lit_tw_env, X(1))
    b.call_ext(2, "lists", "dropwhile")                 # [6, 3, 1]
    b.move(I(0), X(1))
    b.call(2, 207)                                      # 10
    b.is_eq_exact(220, X(0), I(10))
    b.gc_bif2(220, 2, "erlang", "+", Y(0), X(0), Y(0))  # Y0 = 273

    b.make_fun3(f_skip99, X(0), [])
    b.move(lit_tw_skip, X(1))
    b.call_ext(2, "lists", "dropwhile")                 # [3, 99] (never hits 99)
    b.get_list(X(0), X(1), X(2))
    b.get_list(X(2), X(3), X(4))
    b.is_nil(220, X(4))
    b.is_eq_exact(220, X(1), I(3))
    b.is_eq_exact(220, X(3), I(99))
    b.gc_bif2(220, 2, "erlang", "+", Y(0), X(3), Y(0))  # Y0 = 372

    # Short-circuit FIFO mailbox check for dropwhile: expects 1, 2, 5 then empty
    b.bif0("erlang", "self", X(2))
    b.make_fun3(f_send_lt5, X(0), [X(2)])
    b.move(lit_tw_send, X(1))
    b.call_ext(2, "lists", "dropwhile")                 # [5, 6, 7]
    b.move(I(0), X(1))
    b.call(2, 207)                                      # 18
    b.is_eq_exact(220, X(0), I(18))
    b.gc_bif2(220, 2, "erlang", "+", Y(0), X(0), Y(0))  # Y0 = 390
    b.move(I(1), X(0)); b.call(1, 223)
    b.move(I(2), X(0)); b.call(1, 223)
    b.move(I(5), X(0)); b.call(1, 223)
    b.call(0, 226)                                      # assert mailbox empty
    b.gc_bif2(220, 2, "erlang", "+", Y(0), I(8), Y(0))  # Y0 = 398

    b.put_tuple2(X(0), [b.A("ok"), Y(0)])
    b.deallocate(5)
    b.ret()

    # === multi_asset/0 -> {ok, multi_ok} ===
    # Verifies concurrent open handles for real pal-test hello.txt & config.txt.
    b.label(3)
    b.func_info("multi_asset", 0)
    b.label(4)
    b.allocate(2, 0)
    # 1. Open hello.txt (15 bytes)
    b.move(lit_hello_hash, X(0))
    b.call_ext(1, "rbt_cap", "pkg_open_bin")
    b.is_tuple(220, X(0))
    b.test_arity(220, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, Y(0))                  # Y0 = hello handle
    b.get_tuple_element(X(0), 2, X(2))
    b.is_eq_exact(220, X(1), b.A("ok"))
    b.is_eq_exact(220, X(2), I(len(PAL_TEST_HELLO_BYTES)))

    # 2. Open config.txt (17 bytes) while hello.txt is STILL open
    b.move(lit_config_hash, X(0))
    b.call_ext(1, "rbt_cap", "pkg_open_bin")
    b.is_tuple(220, X(0))
    b.test_arity(220, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, Y(1))                  # Y1 = config handle
    b.get_tuple_element(X(0), 2, X(2))
    b.is_eq_exact(220, X(1), b.A("ok"))
    b.is_eq_exact(220, X(2), I(len(PAL_TEST_CONFIG_BYTES)))

    # 3. Read full hello.txt
    b.move(Y(0), X(0))
    b.move(I(0), X(1))
    b.move(I(15), X(2))
    b.call_ext(3, "rbt_cap", "pkg_read")
    b.is_eq_exact(220, X(0), lit_hello_bytes)

    # 4. Stream-read config.txt in two chunks + EOF
    b.move(Y(1), X(0))
    b.move(I(0), X(1))
    b.move(I(10), X(2))
    b.call_ext(3, "rbt_cap", "pkg_read")
    b.is_eq_exact(220, X(0), lit_cfg_c1)

    b.move(Y(1), X(0))
    b.move(I(10), X(1))
    b.move(I(16), X(2))
    b.call_ext(3, "rbt_cap", "pkg_read")
    b.is_eq_exact(220, X(0), lit_cfg_c2)

    b.move(Y(1), X(0))
    b.move(I(17), X(1))
    b.move(I(8), X(2))
    b.call_ext(3, "rbt_cap", "pkg_read")
    b.is_eq_exact(220, X(0), lit_empty_bin)

    # 5. Close hello.txt; config.txt MUST remain readable
    b.move(Y(0), X(0))
    b.call_ext(1, "rbt_cap", "pkg_close")
    b.is_eq_exact(220, X(0), b.A("ok"))

    b.move(Y(1), X(0))
    b.move(I(0), X(1))
    b.move(I(3), X(2))
    b.call_ext(3, "rbt_cap", "pkg_read")
    b.is_eq_exact(220, X(0), lit_cfg_p3)

    # Stale hello.txt read/close -> {error, enoent}
    b.move(Y(0), X(0))
    b.move(I(0), X(1))
    b.move(I(4), X(2))
    b.call_ext(3, "rbt_cap", "pkg_read")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(220, X(1), b.A("error"))
    b.is_eq_exact(220, X(2), b.A("enoent"))

    b.move(Y(0), X(0))
    b.call_ext(1, "rbt_cap", "pkg_close")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(220, X(1), b.A("error"))
    b.is_eq_exact(220, X(2), b.A("enoent"))

    # 6. Close config.txt; stale read/close -> {error, enoent}
    b.move(Y(1), X(0))
    b.call_ext(1, "rbt_cap", "pkg_close")
    b.is_eq_exact(220, X(0), b.A("ok"))

    b.move(Y(1), X(0))
    b.move(I(0), X(1))
    b.move(I(4), X(2))
    b.call_ext(3, "rbt_cap", "pkg_read")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(220, X(1), b.A("error"))
    b.is_eq_exact(220, X(2), b.A("enoent"))

    b.move(Y(1), X(0))
    b.call_ext(1, "rbt_cap", "pkg_close")
    b.get_tuple_element(X(0), 0, X(1))
    b.get_tuple_element(X(0), 1, X(2))
    b.is_eq_exact(220, X(1), b.A("error"))
    b.is_eq_exact(220, X(2), b.A("enoent"))

    b.put_tuple2(X(0), [b.A("ok"), b.A("multi_ok")])
    b.deallocate(2)
    b.ret()

    # === tail_case/1 (1..4) ===
    b.label(9)
    b.func_info("tail_case", 1)
    b.label(10)
    b.select_val(X(0), 220, [(I(1), 11), (I(2), 12), (I(3), 13), (I(4), 14)])
    b.label(11)
    b.move(lit_12, X(0))
    b.move(lit_4050, X(1))
    b.call_ext_only(2, "lists", "zip")
    b.label(12)
    b.move(lit_pairs_123, X(0))
    b.call_ext_only(1, "lists", "unzip")
    b.label(13)
    b.make_fun3(f_lt4, X(0), [])
    b.move(lit_tw_mix, X(1))
    b.call_ext_only(2, "lists", "takewhile")
    b.label(14)
    b.make_fun3(f_lt4, X(0), [])
    b.move(lit_tw_mix, X(1))
    b.call_ext_only(2, "lists", "dropwhile")

    # === preempt_main/0 -> {ok, Sum} ===
    b.label(19)
    b.func_info("preempt_main", 0)
    b.label(20)
    b.allocate(2, 0)
    b.move(I(25), X(0))
    b.move(NIL(), X(1))
    b.call(2, 204)                                      # range(1..25)
    b.move(X(0), Y(0))
    b.make_fun3(f_preempt, X(0), [])
    b.move(Y(0), X(1))
    b.call_ext(2, "lists", "takewhile")                 # 1..15 -> sum 120
    b.move(I(0), X(1))
    b.call(2, 207)
    b.move(X(0), Y(1))
    b.make_fun3(f_preempt, X(0), [])
    b.move(Y(0), X(1))
    b.call_ext(2, "lists", "dropwhile")                 # 16..25 -> sum 205
    b.move(I(0), X(1))
    b.call(2, 207)
    b.gc_bif2(220, 2, "erlang", "+", Y(1), X(0), X(1))  # 325
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(2)
    b.ret()

    # === grow_main/0 -> {ok, Sum} (forces GC + 3p->4p dynamic arena growth) ===
    b.label(21)
    b.func_info("grow_main", 0)
    b.label(22)
    b.allocate(2, 0)
    b.move(I(80), X(0))
    b.move(NIL(), X(1))
    b.call(2, 204)                                      # range(1..80) (160 words)
    b.move(X(0), Y(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "lists", "zip")                       # 400 words -> grows 3p->4p!
    b.call_ext(1, "lists", "unzip")                     # 323 words
    b.get_tuple_element(X(0), 0, X(1))
    b.move(X(1), Y(0))
    b.make_fun3(f_lt_env50, X(0), [])
    b.move(Y(0), X(1))
    b.call_ext(2, "lists", "takewhile")                 # 1..50 -> sum 1275
    b.move(I(0), X(1))
    b.call(2, 207)
    b.move(X(0), Y(1))
    b.make_fun3(f_lt_env50, X(0), [])
    b.move(Y(0), X(1))
    b.call_ext(2, "lists", "dropwhile")                 # 51..80 -> sum 1965
    b.move(I(0), X(1))
    b.call(2, 207)
    b.gc_bif2(220, 2, "erlang", "+", Y(1), X(0), X(1))  # 3240
    b.put_tuple2(X(0), [b.A("ok"), X(1)])
    b.deallocate(2)
    b.ret()

    # === crash_case/1 (1..2) ===
    b.label(23)
    b.func_info("crash_case", 1)
    b.label(24)
    b.select_val(X(0), 220, [(I(1), 25), (I(2), 26)])
    b.label(25)
    b.make_fun3(f_boom, X(0), [])
    b.move(lit_123, X(1))
    b.call_ext_only(2, "lists", "takewhile")
    b.label(26)
    b.make_fun3(f_boom, X(0), [])
    b.move(lit_123, X(1))
    b.call_ext_only(2, "lists", "dropwhile")

    # === cc_case/1 (1..4) ===
    b.label(29)
    b.func_info("cc_case", 1)
    b.label(30)
    b.select_val(X(0), 220, [(I(1), 31), (I(2), 32), (I(3), 33), (I(4), 34)])
    b.label(31)
    b.make_fun3(f_bad42, X(0), [])
    b.move(lit_123, X(1))
    b.call_ext_only(2, "lists", "takewhile")
    b.label(32)
    b.make_fun3(f_badtup, X(0), [])
    b.move(lit_1, X(1))
    b.call_ext_only(2, "lists", "takewhile")
    b.label(33)
    b.make_fun3(f_bad42, X(0), [])
    b.move(lit_123, X(1))
    b.call_ext_only(2, "lists", "dropwhile")
    b.label(34)
    b.make_fun3(f_badtup, X(0), [])
    b.move(lit_1, X(1))
    b.call_ext_only(2, "lists", "dropwhile")

    # === badarg_case/1 (1..26) ===
    b.label(39)
    b.func_info("badarg_case", 1)
    b.label(40)
    b.select_val(
        X(0),
        220,
        [(I(i), 40 + i) for i in range(1, 27)],
    )
    # 1: zip len mismatch 1 < 2
    b.label(41)
    b.move(lit_1, X(0)); b.move(lit_12, X(1)); b.call_ext_only(2, "lists", "zip")
    # 2: zip len mismatch 2 > 1
    b.label(42)
    b.move(lit_12, X(0)); b.move(lit_1, X(1)); b.call_ext_only(2, "lists", "zip")
    # 3: zip [] vs [1]
    b.label(43)
    b.move(NIL(), X(0)); b.move(lit_1, X(1)); b.call_ext_only(2, "lists", "zip")
    # 4: zip [1] vs []
    b.label(44)
    b.move(lit_1, X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "zip")
    # 5: zip non-list left
    b.label(45)
    b.move(b.A("bad"), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "zip")
    # 6: zip non-list right
    b.label(46)
    b.move(NIL(), X(0)); b.move(I(7), X(1)); b.call_ext_only(2, "lists", "zip")
    # 7: zip improper left
    b.label(47)
    b.test_heap(2, 0); b.put_list(I(1), I(2), X(0)); b.move(lit_1, X(1))
    b.call_ext_only(2, "lists", "zip")
    # 8: zip improper right
    b.label(48)
    b.test_heap(2, 0); b.put_list(I(1), I(2), X(1)); b.move(lit_1, X(0))
    b.call_ext_only(2, "lists", "zip")
    # 9: unzip non-list
    b.label(49)
    b.move(b.A("bad"), X(0)); b.call_ext_only(1, "lists", "unzip")
    # 10: unzip improper tail
    b.label(50)
    b.test_heap(5, 0); b.put_tuple2(X(1), [I(1), I(2)]); b.put_list(X(1), b.A("bad"), X(0))
    b.call_ext_only(1, "lists", "unzip")
    # 11: unzip non-tuple element
    b.label(51)
    b.move(lit_1, X(0)); b.call_ext_only(1, "lists", "unzip")
    # 12: unzip 1-tuple element
    b.label(52)
    b.test_heap(4, 0); b.put_tuple2(X(1), [I(1)]); b.put_list(X(1), NIL(), X(0))
    b.call_ext_only(1, "lists", "unzip")
    # 13: unzip 3-tuple element
    b.label(53)
    b.test_heap(6, 0); b.put_tuple2(X(1), [I(1), I(2), I(3)]); b.put_list(X(1), NIL(), X(0))
    b.call_ext_only(1, "lists", "unzip")
    # 14: unzip map element (must reject BEAM_HDR_MAP_MAGIC)
    b.label(54)
    b.test_heap(2, 0); b.put_list(lit_empty_map, NIL(), X(0))
    b.call_ext_only(1, "lists", "unzip")
    # 15: unzip closure element (must reject BEAM_HDR_FUN_MAGIC)
    b.label(55)
    b.make_fun3(f_lt4, X(1), [])
    b.test_heap(2, 2); b.put_list(X(1), NIL(), X(0))
    b.call_ext_only(1, "lists", "unzip")
    # 16: takewhile non-fun
    b.label(56)
    b.move(I(42), X(0)); b.move(lit_123, X(1)); b.call_ext_only(2, "lists", "takewhile")
    # 17: takewhile wrong arity
    b.label(57)
    b.make_fun3(f_two_arg, X(0), []); b.move(lit_123, X(1)); b.call_ext_only(2, "lists", "takewhile")
    # 18: takewhile wrong arity on []
    b.label(58)
    b.make_fun3(f_two_arg, X(0), []); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "takewhile")
    # 19: takewhile non-list
    b.label(59)
    b.make_fun3(f_lt4, X(0), []); b.move(I(99), X(1)); b.call_ext_only(2, "lists", "takewhile")
    # 20: takewhile improper
    b.label(60)
    b.make_fun3(f_lt4, X(0), [])
    b.test_heap(2, 1); b.put_list(I(1), I(2), X(1))
    b.call_ext_only(2, "lists", "takewhile")
    # 21: takewhile non-tail bif2
    b.label(61)
    b.make_fun3(f_lt4, X(0), [])
    b.bif2(0, "lists", "takewhile", X(0), lit_123, X(0))
    b.ret()
    # 22: dropwhile non-fun
    b.label(62)
    b.move(b.A("bad"), X(0)); b.move(lit_123, X(1)); b.call_ext_only(2, "lists", "dropwhile")
    # 23: dropwhile wrong arity
    b.label(63)
    b.make_fun3(f_two_arg, X(0), []); b.move(lit_123, X(1)); b.call_ext_only(2, "lists", "dropwhile")
    # 24: dropwhile wrong arity on []
    b.label(64)
    b.make_fun3(f_two_arg, X(0), []); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "dropwhile")
    # 25: dropwhile non-list
    b.label(65)
    b.make_fun3(f_lt4, X(0), []); b.move(b.A("bad"), X(1)); b.call_ext_only(2, "lists", "dropwhile")
    # 26: dropwhile improper
    b.label(66)
    b.make_fun3(f_lt4, X(0), [])
    b.test_heap(2, 1); b.put_list(I(1), I(2), X(1))
    b.call_ext_only(2, "lists", "dropwhile")

    # === cycle_case/2 (List, Kind 1..5) ===
    b.label(73)
    b.func_info("cycle_case", 2)
    b.label(74)
    b.select_val(X(1), 220, [(I(1), 75), (I(2), 76), (I(3), 77), (I(4), 78), (I(5), 79)])
    b.label(75)
    b.move(lit_1, X(1)); b.call_ext_only(2, "lists", "zip")
    b.label(76)
    b.move(X(0), X(1)); b.move(lit_1, X(0)); b.call_ext_only(2, "lists", "zip")
    b.label(77)
    b.call_ext_only(1, "lists", "unzip")
    b.label(78)
    b.move(X(0), X(1)); b.make_fun3(f_lt4, X(0), []); b.call_ext_only(2, "lists", "takewhile")
    b.label(79)
    b.move(X(0), X(1)); b.make_fun3(f_lt4, X(0), []); b.call_ext_only(2, "lists", "dropwhile")

    # === heap_limit_case/1 (1..2) under tight 3-page cap (512 words) ===
    b.label(95)
    b.func_info("heap_limit_case", 1)
    b.label(96)
    b.select_val(X(0), 220, [(I(1), 97), (I(2), 98)])
    # 1: zip 80+80 -> needs 400 words + 160 input = 560 > 512
    b.label(97)
    b.allocate(1, 0)
    b.move(I(80), X(0)); b.move(NIL(), X(1)); b.call(2, 204)
    b.move(X(0), X(1))
    b.call_ext_last(2, "lists", "zip", 1)
    # 2: unzip 75 pairs -> needs 303 words + 375 input = 678 > 512
    b.label(98)
    b.allocate(1, 0)
    b.move(I(75), X(0)); b.move(NIL(), X(1)); b.call(2, 216)
    b.call_ext_last(1, "lists", "unzip", 1)

    # === unknown_case/1 (1..5) ===
    b.label(101)
    b.func_info("unknown_case", 1)
    b.label(102)
    b.select_val(X(0), 220, [(I(1), 103), (I(2), 104), (I(3), 105), (I(4), 106), (I(5), 107)])
    b.label(103)
    b.move(NIL(), X(0)); b.call_ext_only(1, "lists", "zip")
    b.label(104)
    b.move(NIL(), X(0)); b.move(NIL(), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "zip")
    b.label(105)
    b.move(NIL(), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "unzip")
    b.label(106)
    b.move(NIL(), X(0)); b.call_ext_only(1, "lists", "takewhile")
    b.label(107)
    b.move(NIL(), X(0)); b.move(NIL(), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "dropwhile")

    # === gc_takewhile_env/0 -> {ok, Sum} (Cheney GC survival mid-takewhile) ===
    b.label(113)
    b.func_info("gc_takewhile_env", 0)
    b.label(114)
    b.allocate(1, 0)
    b.move(I(30), X(0)); b.move(NIL(), X(1)); b.call(2, 204)
    b.test_heap(3, 1)
    b.put_tuple2(X(2), [I(21), b.A("tag")])
    b.move(X(0), X(1))
    b.make_fun3(f_gt_env, X(0), [X(2)])
    b.call_ext(2, "lists", "takewhile")                 # 1..20 -> sum 210
    b.move(I(0), X(1))
    b.call(2, 207)
    b.put_tuple2(X(0), [b.A("ok"), X(0)])
    b.deallocate(1)
    b.ret()

    # ------------------------------------------------------------------
    # Lambda bodies
    # ------------------------------------------------------------------
    b.label(120); b.func_info("f_lt4", 1); b.label(121)
    b.bif2(220, "erlang", "<", X(0), I(4), X(0)); b.ret()

    b.label(122); b.func_info("f_lt10", 1); b.label(123)
    b.bif2(220, "erlang", "<", X(0), I(10), X(0)); b.ret()

    b.label(124); b.func_info("f_lt0", 1); b.label(125)
    b.bif2(220, "erlang", "<", X(0), I(0), X(0)); b.ret()

    b.label(126); b.func_info("f_lt_env", 2); b.label(127)
    b.bif2(220, "erlang", "<", X(0), X(1), X(0)); b.ret()

    b.label(128); b.func_info("f_skip99", 1); b.label(129)
    b.is_eq_exact(130, X(0), I(99))
    b.badmatch(X(0))
    b.label(130)
    b.bif2(220, "erlang", "<", X(0), I(3), X(0)); b.ret()

    b.label(131); b.func_info("f_send_lt5", 2); b.label(132)
    b.allocate(1, 2)
    b.move(X(0), Y(0))
    b.move(X(1), X(0))
    b.move(Y(0), X(1))
    b.send()
    b.bif2(220, "erlang", "<", Y(0), I(5), X(0))
    b.deallocate(1); b.ret()

    b.label(133); b.func_info("f_nested_tw", 2); b.label(134)
    b.move(X(0), X(2)); b.move(X(1), X(0)); b.move(X(2), X(1))
    b.call_ext_only(2, "lists", "takewhile")

    b.label(135); b.func_info("f_boom", 1); b.label(136)
    b.is_eq_exact(137, X(0), I(2))
    b.badmatch(X(0))
    b.label(137)
    b.move(b.A("true"), X(0)); b.ret()

    b.label(138); b.func_info("f_bad42", 1); b.label(139)
    b.move(I(42), X(0)); b.ret()

    b.label(140); b.func_info("f_badtup", 1); b.label(141)
    b.move(lit_bad_tup, X(0)); b.ret()

    b.label(142); b.func_info("f_preempt", 1); b.label(143)
    b.allocate(1, 1)
    b.move(X(0), Y(0))
    b.move(I(5), X(0))
    b.call(1, 214)
    b.bif2(220, "erlang", "=<", Y(0), I(15), X(0))
    b.deallocate(1); b.ret()

    b.label(144); b.func_info("f_gt_env", 2); b.label(145)
    b.allocate(2, 2)
    b.move(X(0), Y(0))
    b.get_tuple_element(X(1), 0, Y(1))
    b.move(I(6), X(0))
    b.call(1, 218)                                      # churn 6 tuples (triggers GC!)
    b.bif2(220, "erlang", "<", Y(0), Y(1), X(0))
    b.deallocate(2); b.ret()

    b.label(146); b.func_info("f_lt_env50", 1); b.label(147)
    b.bif2(220, "erlang", "=<", X(0), I(50), X(0)); b.ret()

    b.label(148); b.func_info("f_two_arg", 2); b.label(149)
    b.gc_bif2(220, 2, "erlang", "+", X(0), X(1), X(0)); b.ret()

    # ------------------------------------------------------------------
    # Helpers
    # ------------------------------------------------------------------
    # sum_pairs(List) -> sum of A+B
    b.label(200); b.func_info("sum_pairs", 1); b.label(201)
    b.move(I(0), X(1))
    b.call_only(2, 202)
    b.label(202)
    b.is_nil(203, X(0)); b.move(X(1), X(0)); b.ret()
    b.label(203)
    b.get_list(X(0), X(2), X(0))
    b.get_tuple_element(X(2), 0, X(3))
    b.get_tuple_element(X(2), 1, X(4))
    b.gc_bif2(220, 5, "erlang", "+", X(1), X(3), X(1))
    b.gc_bif2(220, 5, "erlang", "+", X(1), X(4), X(1))
    b.call_only(2, 202)

    # range(N, Acc) -> [1..N | Acc]
    b.label(204)
    b.is_eq_exact(205, X(0), I(0)); b.move(X(1), X(0)); b.ret()
    b.label(205)
    b.test_heap(2, 2); b.put_list(X(0), X(1), X(1))
    b.gc_bif2(220, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 204)

    # sum_list(List, Acc)
    b.label(206); b.func_info("sum_list", 2); b.label(207)
    b.is_nil(208, X(0)); b.move(X(1), X(0)); b.ret()
    b.label(208)
    b.get_list(X(0), X(2), X(0))
    b.gc_bif2(220, 3, "erlang", "+", X(1), X(2), X(1))
    b.call_only(2, 207)

    # burn(N) -> ok
    b.label(213); b.func_info("burn", 1); b.label(214)
    b.is_eq_exact(215, X(0), I(0)); b.move(b.A("ok"), X(0)); b.ret()
    b.label(215)
    b.gc_bif2(220, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 214)

    # pair_range(N, Acc) -> [{1,1}..{N,N} | Acc]
    b.label(216)
    b.is_eq_exact(217, X(0), I(0)); b.move(X(1), X(0)); b.ret()
    b.label(217)
    b.test_heap(5, 2)
    b.put_tuple2(X(2), [X(0), X(0)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(220, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 216)

    # churn(N) -> ok (allocates N 4-tuples to trigger GC)
    b.label(218)
    b.is_eq_exact(219, X(0), I(0)); b.move(b.A("ok"), X(0)); b.ret()
    b.label(219)
    b.test_heap(5, 1)
    b.put_tuple2(X(1), [X(0), X(0), X(0), X(0)])
    b.gc_bif2(220, 1, "erlang", "-", X(0), I(1), X(0))
    b.call_only(1, 218)

    # expect_recv(Expected) -> ok
    b.label(222); b.func_info("expect_recv", 1); b.label(223)
    b.loop_rec(224, X(1))
    b.remove_message()
    b.is_eq_exact(220, X(1), X(0))
    b.move(b.A("ok"), X(0))
    b.ret()
    b.label(224)
    b.wait(223)

    # assert_empty() -> ok
    b.label(225); b.func_info("assert_empty", 0); b.label(226)
    b.loop_rec(227, X(0))
    b.badmatch(X(0))
    b.label(227)
    b.timeout()
    b.move(b.A("ok"), X(0))
    b.ret()

    # Assert trap
    b.label(220)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w17_lists_util() -> bytes:
    """Wave 17: lists:{split/2, seq/2, seq/3, last/1, nthtail/2, nth/2}."""
    b = BeamBuilder("w17_lists_util")
    for fn, arity, lbl in [
        ("main", 0, 2),
        ("grow_main", 0, 11),
        ("badarg_case", 1, 21),
        ("fc_case", 1, 61),
        ("cycle_case", 2, 101),
        ("heap_limit_case", 1, 121),
        ("unknown_case", 1, 141),
        ("tail_seq", 2, 161),
        ("tail_seq3", 3, 163),
        ("tail_split", 2, 165),
        ("tail_last", 1, 167),
        ("tail_nth", 2, 169),
        ("tail_nthtail", 2, 171),
    ]:
        b.export(fn, arity, lbl)

    def make_list(elems: List[Op], dst: Op, live: int, tail: Op | None = None) -> None:
        if tail is None:
            b.move(NIL(), dst)
        else:
            b.move(tail, dst)
        if not elems:
            return
        b.test_heap(2 * len(elems), live)
        for e in reversed(elems):
            b.put_list(e, dst, dst)

    def make_tuple(elems: List[Op], dst: Op, live: int) -> None:
        b.test_heap(len(elems) + 1, live)
        b.put_tuple2(dst, elems)

    def assert_eq(got: Op, exp: Op) -> None:
        b.is_eq_exact(220, got, exp)

    SMALL_MIN = -(1 << 60)
    SMALL_MAX = (1 << 60) - 1

    # main() -> {ok, 1717}
    b.label(1); b.func_info("main", 0); b.label(2)
    b.allocate(4, 0)

    # --- lists:seq/2 ---
    b.move(I(1), X(0)); b.move(I(5), X(1))
    b.call_ext(2, "lists", "seq")
    make_list([I(1), I(2), I(3), I(4), I(5)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(5), X(0)); b.move(I(5), X(1))
    b.call_ext(2, "lists", "seq")
    make_list([I(5)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(5), X(0)); b.move(I(4), X(1))
    b.call_ext(2, "lists", "seq")
    assert_eq(X(0), NIL())

    b.move(I(-3), X(0)); b.move(I(2), X(1))
    b.call_ext(2, "lists", "seq")
    make_list([I(-3), I(-2), I(-1), I(0), I(1), I(2)], X(1), 1)
    assert_eq(X(0), X(1))

    # seq(1, 4) via bif2 (non-tail)
    b.bif2(0, "lists", "seq", I(1), I(4), X(0))
    make_list([I(1), I(2), I(3), I(4)], X(1), 1)
    assert_eq(X(0), X(1))

    # --- lists:seq/3 ---
    b.move(I(1), X(0)); b.move(I(5), X(1)); b.move(I(2), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(1), I(3), I(5)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(1), X(0)); b.move(I(6), X(1)); b.move(I(2), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(1), I(3), I(5)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(5), X(0)); b.move(I(1), X(1)); b.move(I(-2), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(5), I(3), I(1)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(5), X(0)); b.move(I(0), X(1)); b.move(I(-2), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(5), I(3), I(1)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(5), X(0)); b.move(I(5), X(1)); b.move(I(0), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(5)], X(1), 1)
    assert_eq(X(0), X(1))

    # Empty step ranges
    for a, c, d in [(1, -1, 2), (1, 3, -2), (1, 0, 1), (1, 2, -1),
                    (-1, SMALL_MIN, SMALL_MAX), (0, SMALL_MAX, SMALL_MIN),
                    (-1, SMALL_MAX, SMALL_MIN)]:
        b.move(I(a), X(0)); b.move(I(c), X(1)); b.move(I(d), X(2))
        b.call_ext(3, "lists", "seq")
        assert_eq(X(0), NIL())

    # Signed 61-bit extremes (zero UB)
    b.move(I(SMALL_MIN), X(0)); b.move(I(SMALL_MAX), X(1)); b.move(I(SMALL_MAX), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(SMALL_MIN), I(-1), I(SMALL_MAX - 1)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(SMALL_MAX), X(0)); b.move(I(SMALL_MIN), X(1)); b.move(I(-SMALL_MAX), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(SMALL_MAX), I(0), I(SMALL_MIN + 1)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(SMALL_MAX), X(0)); b.move(I(SMALL_MIN), X(1)); b.move(I(SMALL_MIN), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(SMALL_MAX), I(-1)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(SMALL_MIN), X(0)); b.move(I(SMALL_MIN), X(1)); b.move(I(0), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(SMALL_MIN)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(SMALL_MAX), X(0)); b.move(I(SMALL_MAX), X(1)); b.move(I(0), X(2))
    b.call_ext(3, "lists", "seq")
    make_list([I(SMALL_MAX)], X(1), 1)
    assert_eq(X(0), X(1))

    # seq(2, 10, 3) via gc_bif3 (non-tail)
    b.gc_bif3(0, 0, "lists", "seq", I(2), I(10), I(3), X(0))
    make_list([I(2), I(5), I(8)], X(1), 1)
    assert_eq(X(0), X(1))

    # --- lists:split/2 ---
    b.move(I(0), X(0)); b.move(NIL(), X(1))
    b.call_ext(2, "lists", "split")
    make_tuple([NIL(), NIL()], X(1), 1)
    assert_eq(X(0), X(1))

    # Build [10, 20, 30] in Y(0)
    make_list([I(10), I(20), I(30)], X(0), 0)
    b.move(X(0), Y(0))

    b.move(I(0), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "split")
    make_tuple([NIL(), Y(0)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(1), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "split")
    make_list([I(10)], X(2), 1)
    make_list([I(20), I(30)], X(3), 3)
    make_tuple([X(2), X(3)], X(1), 4)
    assert_eq(X(0), X(1))

    # split(2, [10, 20, 30]) via bif2 (non-tail)
    b.bif2(0, "lists", "split", I(2), Y(0), X(0))
    make_list([I(10), I(20)], X(2), 1)
    make_list([I(30)], X(3), 3)
    make_tuple([X(2), X(3)], X(1), 4)
    assert_eq(X(0), X(1))

    b.move(I(3), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "split")
    make_tuple([Y(0), NIL()], X(1), 1)
    assert_eq(X(0), X(1))

    # split(2, [{a, 1}, {b, 2}, {c, 3}]) boxed elements
    make_tuple([b.A("a"), I(1)], X(1), 0)
    make_tuple([b.A("b"), I(2)], X(2), 2)
    make_tuple([b.A("c"), I(3)], X(3), 3)
    make_list([X(1), X(2), X(3)], X(0), 4)
    b.move(X(0), Y(1))
    b.move(I(2), X(0)); b.move(Y(1), X(1))
    b.call_ext(2, "lists", "split")
    make_tuple([b.A("a"), I(1)], X(1), 1)
    make_tuple([b.A("b"), I(2)], X(2), 2)
    make_tuple([b.A("c"), I(3)], X(3), 3)
    make_list([X(1), X(2)], X(4), 4)
    make_list([X(3)], X(5), 5)
    make_tuple([X(4), X(5)], X(6), 6)
    assert_eq(X(0), X(6))

    # --- lists:last/1 ---
    make_list([I(42)], X(0), 0)
    b.call_ext(1, "lists", "last")
    assert_eq(X(0), I(42))

    b.move(Y(0), X(0))
    b.call_ext(1, "lists", "last")
    assert_eq(X(0), I(30))

    b.move(Y(1), X(0))
    b.call_ext(1, "lists", "last")
    make_tuple([b.A("c"), I(3)], X(1), 1)
    assert_eq(X(0), X(1))

    b.bif1(0, "lists", "last", Y(0), X(0))
    assert_eq(X(0), I(30))

    # --- lists:nth/2 ---
    b.move(I(1), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "nth")
    assert_eq(X(0), I(10))

    b.bif2(0, "lists", "nth", I(2), Y(0), X(0))
    assert_eq(X(0), I(20))

    b.move(I(3), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "nth")
    assert_eq(X(0), I(30))

    # nth(1, [77 | 88]) == 77 (exact OTP improper-tail behavior)
    make_list([I(77)], X(0), 0, tail=I(88))
    b.move(X(0), Y(2))
    b.move(I(1), X(0)); b.move(Y(2), X(1))
    b.call_ext(2, "lists", "nth")
    assert_eq(X(0), I(77))

    # --- lists:nthtail/2 ---
    b.move(I(0), X(0)); b.move(NIL(), X(1))
    b.call_ext(2, "lists", "nthtail")
    assert_eq(X(0), NIL())

    b.move(I(0), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "nthtail")
    assert_eq(X(0), Y(0))

    # nthtail(0, [77 | 88]) == [77 | 88]
    b.move(I(0), X(0)); b.move(Y(2), X(1))
    b.call_ext(2, "lists", "nthtail")
    assert_eq(X(0), Y(2))

    # nthtail(1, [77 | 88]) == 88
    b.move(I(1), X(0)); b.move(Y(2), X(1))
    b.call_ext(2, "lists", "nthtail")
    assert_eq(X(0), I(88))

    b.move(I(1), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "nthtail")
    make_list([I(20), I(30)], X(1), 1)
    assert_eq(X(0), X(1))

    b.bif2(0, "lists", "nthtail", I(2), Y(0), X(0))
    make_list([I(30)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(3), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "nthtail")
    assert_eq(X(0), NIL())

    # Composition: split(3, seq(1, 6)) -> {L1, L2}
    b.move(I(1), X(0)); b.move(I(6), X(1))
    b.call_ext(2, "lists", "seq")
    b.move(X(0), X(1)); b.move(I(3), X(0))
    b.call_ext(2, "lists", "split")
    b.get_tuple_element(X(0), 0, Y(0))  # L1 = [1, 2, 3]
    b.get_tuple_element(X(0), 1, Y(1))  # L2 = [4, 5, 6]
    b.move(Y(0), X(0)); b.call_ext(1, "lists", "last"); assert_eq(X(0), I(3))
    b.move(I(1), X(0)); b.move(Y(1), X(1)); b.call_ext(2, "lists", "nth"); assert_eq(X(0), I(4))
    b.move(I(2), X(0)); b.move(Y(1), X(1)); b.call_ext(2, "lists", "nthtail")
    make_list([I(6)], X(1), 1); assert_eq(X(0), X(1))
    b.move(Y(1), X(0)); b.call_ext(1, "lists", "last"); assert_eq(X(0), I(6))

    # Tail-position call_ext_only checks
    b.move(I(10), X(0)); b.move(I(12), X(1))
    b.call(2, 161)
    make_list([I(10), I(11), I(12)], X(1), 1); assert_eq(X(0), X(1))

    b.move(I(10), X(0)); b.move(I(4), X(1)); b.move(I(-3), X(2))
    b.call(3, 163)
    make_list([I(10), I(7), I(4)], X(1), 1); assert_eq(X(0), X(1))

    b.move(I(2), X(0)); b.move(Y(0), X(1))
    b.call(2, 165)
    make_list([I(1), I(2)], X(2), 1)
    make_list([I(3)], X(3), 3)
    make_tuple([X(2), X(3)], X(1), 4)
    assert_eq(X(0), X(1))

    b.move(Y(1), X(0)); b.call(1, 167); assert_eq(X(0), I(6))
    b.move(I(2), X(0)); b.move(Y(1), X(1)); b.call(2, 169); assert_eq(X(0), I(5))
    b.move(I(1), X(0)); b.move(Y(1), X(1)); b.call(2, 171)
    make_list([I(5), I(6)], X(1), 1); assert_eq(X(0), X(1))

    make_tuple([b.A("ok"), I(1717)], X(0), 0)
    b.deallocate(4)
    b.ret()

    # grow_main() -> {ok, 861}
    b.label(10); b.func_info("grow_main", 0); b.label(11)
    b.allocate(2, 0)
    b.move(I(1), X(0)); b.move(I(300), X(1))
    b.call_ext(2, "lists", "seq")
    b.move(X(0), X(1)); b.move(I(150), X(0))
    b.call_ext(2, "lists", "split")
    b.get_tuple_element(X(0), 0, Y(0))  # [1..150]
    b.get_tuple_element(X(0), 1, Y(1))  # [151..300]
    b.move(Y(0), X(0)); b.call_ext(1, "lists", "last"); assert_eq(X(0), I(150))
    b.move(I(1), X(0)); b.move(Y(1), X(1)); b.call_ext(2, "lists", "nth"); assert_eq(X(0), I(151))
    b.move(Y(1), X(0)); b.call_ext(1, "lists", "last"); assert_eq(X(0), I(300))
    b.move(I(100), X(0)); b.move(Y(1), X(1)); b.call_ext(2, "lists", "nthtail")
    b.move(X(0), X(1)); b.move(I(10), X(0)); b.call_ext(2, "lists", "nth")
    assert_eq(X(0), I(260))
    make_tuple([b.A("ok"), I(861)], X(0), 0)
    b.deallocate(2)
    b.ret()

    # badarg_case(N) -> 23 cases raising badarg
    b.label(20); b.func_info("badarg_case", 1); b.label(21)
    b.select_val(X(0), 220, [(I(i), 21 + i) for i in range(1, 24)])
    b.label(22); make_list([I(1), I(2)], X(1), 0); b.move(I(-1), X(0)); b.call_ext_only(2, "lists", "split")
    b.label(23); make_list([I(1), I(2)], X(1), 0); b.move(b.A("a"), X(0)); b.call_ext_only(2, "lists", "split")
    b.label(24); make_list([I(1), I(2)], X(1), 0); b.move(I(3), X(0)); b.call_ext_only(2, "lists", "split")
    b.label(25); b.move(I(1), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "split")
    b.label(26); b.move(I(0), X(0)); b.move(I(42), X(1)); b.call_ext_only(2, "lists", "split")
    b.label(27); make_list([I(1)], X(1), 0, tail=I(2)); b.move(I(0), X(0)); b.call_ext_only(2, "lists", "split")
    b.label(28); make_list([I(1)], X(1), 0, tail=I(2)); b.move(I(1), X(0)); b.call_ext_only(2, "lists", "split")
    b.label(29); make_list([I(1), I(2)], X(1), 0, tail=I(3)); b.move(I(2), X(0)); b.call_ext_only(2, "lists", "split")
    b.label(30); b.move(I(5), X(0)); b.move(I(3), X(1)); b.call_ext_only(2, "lists", "seq")
    b.label(31); b.move(b.A("a"), X(0)); b.move(I(5), X(1)); b.call_ext_only(2, "lists", "seq")
    b.label(32); b.move(I(1), X(0)); b.move(b.A("a"), X(1)); b.call_ext_only(2, "lists", "seq")
    b.label(33); b.move(I(1), X(0)); b.move(I(5), X(1)); b.move(b.A("a"), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(34); b.move(I(5), X(0)); b.move(I(6), X(1)); b.move(I(0), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(35); b.move(I(5), X(0)); b.move(I(4), X(1)); b.move(I(0), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(36); b.move(I(1), X(0)); b.move(I(-1), X(1)); b.move(I(1), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(37); b.move(I(1), X(0)); b.move(I(-2), X(1)); b.move(I(2), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(38); b.move(I(1), X(0)); b.move(I(3), X(1)); b.move(I(-1), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(39); b.move(I(1), X(0)); b.move(I(4), X(1)); b.move(I(-2), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(40); b.move(I(0), X(0)); b.move(I(SMALL_MIN), X(1)); b.move(I(SMALL_MAX), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(41); b.move(I(-2), X(0)); b.move(I(SMALL_MAX), X(1)); b.move(I(SMALL_MIN), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(42); b.bif2(0, "lists", "seq", I(5), I(3), X(0)); b.ret()
    b.label(43); b.gc_bif3(0, 0, "lists", "seq", I(5), I(6), I(0), X(0)); b.ret()
    b.label(44); make_list([I(1), I(2)], X(1), 0); b.bif2(0, "lists", "split", I(3), X(1), X(0)); b.ret()

    # fc_case(N) -> 21 cases raising function_clause
    b.label(60); b.func_info("fc_case", 1); b.label(61)
    b.select_val(X(0), 220, [(I(i), 61 + i) for i in range(1, 22)])
    b.label(62); b.move(NIL(), X(0)); b.call_ext_only(1, "lists", "last")
    b.label(63); b.move(I(42), X(0)); b.call_ext_only(1, "lists", "last")
    b.label(64); make_list([I(1)], X(0), 0, tail=I(2)); b.call_ext_only(1, "lists", "last")
    b.label(65); make_list([I(1), I(2)], X(0), 0, tail=I(3)); b.call_ext_only(1, "lists", "last")
    b.label(66); make_list([I(1), I(2)], X(1), 0); b.move(I(0), X(0)); b.call_ext_only(2, "lists", "nth")
    b.label(67); make_list([I(1), I(2)], X(1), 0); b.move(I(-1), X(0)); b.call_ext_only(2, "lists", "nth")
    b.label(68); make_list([I(1), I(2)], X(1), 0); b.move(b.A("a"), X(0)); b.call_ext_only(2, "lists", "nth")
    b.label(69); b.move(I(1), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "nth")
    b.label(70); make_list([I(1), I(2)], X(1), 0); b.move(I(3), X(0)); b.call_ext_only(2, "lists", "nth")
    b.label(71); make_list([I(1)], X(1), 0, tail=I(2)); b.move(I(2), X(0)); b.call_ext_only(2, "lists", "nth")
    b.label(72); b.move(I(1), X(0)); b.move(I(42), X(1)); b.call_ext_only(2, "lists", "nth")
    b.label(73); make_list([I(1), I(2)], X(1), 0); b.move(I(-1), X(0)); b.call_ext_only(2, "lists", "nthtail")
    b.label(74); make_list([I(1), I(2)], X(1), 0); b.move(b.A("a"), X(0)); b.call_ext_only(2, "lists", "nthtail")
    b.label(75); b.move(I(0), X(0)); b.move(I(42), X(1)); b.call_ext_only(2, "lists", "nthtail")
    b.label(76); b.move(I(1), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "nthtail")
    b.label(77); make_list([I(1), I(2)], X(1), 0); b.move(I(3), X(0)); b.call_ext_only(2, "lists", "nthtail")
    b.label(78); make_list([I(1)], X(1), 0, tail=I(2)); b.move(I(2), X(0)); b.call_ext_only(2, "lists", "nthtail")
    b.label(79); b.move(I(1), X(0)); b.move(I(42), X(1)); b.call_ext_only(2, "lists", "nthtail")
    b.label(80); b.bif1(0, "lists", "last", NIL(), X(0)); b.ret()
    b.label(81); make_list([I(1), I(2)], X(1), 0); b.bif2(0, "lists", "nth", I(3), X(1), X(0)); b.ret()
    b.label(82); make_list([I(1), I(2)], X(1), 0); b.bif2(0, "lists", "nthtail", I(3), X(1), X(0)); b.ret()

    # cycle_case(Cyc, N) -> 5 forged cyclic list cases
    b.label(100); b.func_info("cycle_case", 2); b.label(101)
    b.select_val(X(1), 220, [(I(i), 101 + i) for i in range(1, 6)])
    b.label(102); b.move(X(0), X(1)); b.move(I(0), X(0)); b.call_ext_only(2, "lists", "split")
    b.label(103); b.move(X(0), X(1)); b.move(I(1), X(0)); b.call_ext_only(2, "lists", "split")
    b.label(104); b.call_ext_only(1, "lists", "last")
    b.label(105); b.move(X(0), X(1)); b.move(I(3), X(0)); b.call_ext_only(2, "lists", "nth")
    b.label(106); b.move(X(0), X(1)); b.move(I(3), X(0)); b.call_ext_only(2, "lists", "nthtail")

    # heap_limit_case(N) -> 5 bounded allocation / overflow cases under 3-page cap
    b.label(120); b.func_info("heap_limit_case", 1); b.label(121)
    b.select_val(X(0), 220, [(I(i), 121 + i) for i in range(1, 6)])
    b.label(122); b.move(I(1), X(0)); b.move(I(300), X(1)); b.call_ext_only(2, "lists", "seq")
    b.label(123); b.move(I(SMALL_MIN), X(0)); b.move(I(SMALL_MAX), X(1)); b.move(I(1), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(124); b.move(I(SMALL_MAX), X(0)); b.move(I(SMALL_MIN), X(1)); b.move(I(-1), X(2)); b.call_ext_only(3, "lists", "seq")
    b.label(125); b.move(I(0), X(0)); b.move(I(10000000000), X(1)); b.call_ext_only(2, "lists", "seq")
    b.label(126)
    b.allocate(0, 0)
    b.move(I(1), X(0)); b.move(I(200), X(1)); b.call_ext(2, "lists", "seq")
    b.move(X(0), X(1)); b.move(I(200), X(0)); b.call_ext_last(2, "lists", "split", 0)

    # unknown_case(N) -> 7 unknown arities failing closed with cap_denied
    b.label(140); b.func_info("unknown_case", 1); b.label(141)
    b.select_val(X(0), 220, [(I(i), 141 + i) for i in range(1, 8)])
    b.label(142); b.move(I(1), X(0)); b.call_ext_only(1, "lists", "split")
    b.label(143); b.move(I(1), X(0)); b.move(NIL(), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "split")
    b.label(144); b.move(I(1), X(0)); b.call_ext_only(1, "lists", "seq")
    b.label(145); b.move(I(1), X(0)); b.move(I(2), X(1)); b.move(I(1), X(2)); b.move(I(0), X(3)); b.call_ext_only(4, "lists", "seq")
    b.label(146); b.move(NIL(), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "last")
    b.label(147); b.move(I(1), X(0)); b.call_ext_only(1, "lists", "nth")
    b.label(148); b.move(I(1), X(0)); b.move(NIL(), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "nthtail")

    # Tail-position wrappers
    b.label(160); b.func_info("tail_seq", 2); b.label(161); b.call_ext_only(2, "lists", "seq")
    b.label(162); b.func_info("tail_seq3", 3); b.label(163); b.call_ext_only(3, "lists", "seq")
    b.label(164); b.func_info("tail_split", 2); b.label(165); b.call_ext_only(2, "lists", "split")
    b.label(166); b.func_info("tail_last", 1); b.label(167); b.call_ext_only(1, "lists", "last")
    b.label(168); b.func_info("tail_nth", 2); b.label(169); b.call_ext_only(2, "lists", "nth")
    b.label(170); b.func_info("tail_nthtail", 2); b.label(171); b.call_ext_only(2, "lists", "nthtail")

    # Assert trap
    b.label(220)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w18_lists_maps() -> bytes:
    """Wave 18: lists:{sum/1, duplicate/2, sublist/2, sublist/3, droplast/1}
    and maps:from_keys/2."""
    b = BeamBuilder("w18_lists_maps")
    A = b.A
    b.export("main", 0, 2)
    b.export("grow_main", 0, 11)
    b.export("badarg_case", 1, 31)
    b.export("system_limit_case", 1, 51)
    b.export("fc_case", 1, 71)
    b.export("cycle_case", 2, 111)
    b.export("heap_limit_case", 1, 131)
    b.export("unknown_case", 1, 151)
    b.export("tail_sum", 1, 171)
    b.export("tail_dup", 2, 173)
    b.export("tail_sub2", 2, 175)
    b.export("tail_sub3", 3, 177)
    b.export("tail_drop", 1, 179)

    def make_list(elems: List[Op], dst: Op, live: int, tail: Op | None = None) -> None:
        if tail is None:
            b.move(NIL(), dst)
        else:
            b.move(tail, dst)
        if not elems:
            return
        b.test_heap(2 * len(elems), live)
        for e in reversed(elems):
            b.put_list(e, dst, dst)

    def make_tuple(elems: List[Op], dst: Op, live: int) -> None:
        b.test_heap(len(elems) + 1, live)
        b.put_tuple2(dst, elems)

    def assert_eq(got: Op, exp: Op) -> None:
        b.is_eq_exact(220, got, exp)

    SMALL_MIN = -(1 << 60)
    SMALL_MAX = (1 << 60) - 1

    # main() -> {ok, 1818}
    b.label(1); b.func_info("main", 0); b.label(2)
    b.allocate(4, 0)

    # --- lists:sum/1 ---
    b.move(NIL(), X(0))
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(0))

    make_list([I(42)], X(0), 0)
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(42))

    make_list([I(1), I(2), I(3), I(4), I(5)], X(0), 0)
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(15))

    make_list([I(-10), I(3), I(-5), I(12)], X(0), 0)
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(0))

    # 61-bit signed wrap semantics (no UB, matches erlang:+/2)
    make_list([I(SMALL_MAX), I(1)], X(0), 0)
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(SMALL_MIN))

    make_list([I(SMALL_MIN), I(-1)], X(0), 0)
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(SMALL_MAX))

    make_list([I(SMALL_MAX), I(SMALL_MIN)], X(0), 0)
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(-1))

    # Non-tail bif1 for lists:sum/1
    make_list([I(7), I(8), I(9)], X(1), 0)
    b.bif1(0, "lists", "sum", X(1), X(0))
    assert_eq(X(0), I(24))

    # --- lists:duplicate/2 ---
    b.move(I(0), X(0)); b.move(A("x"), X(1))
    b.call_ext(2, "lists", "duplicate")
    assert_eq(X(0), NIL())

    # Boxed element with N=0 -> []
    make_tuple([A("pair"), I(7)], X(1), 0)
    b.move(X(1), Y(0))
    b.move(I(0), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "duplicate")
    assert_eq(X(0), NIL())

    b.move(I(1), X(0)); b.move(A("z"), X(1))
    b.call_ext(2, "lists", "duplicate")
    make_list([A("z")], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(I(4), X(0)); b.move(I(9), X(1))
    b.call_ext(2, "lists", "duplicate")
    make_list([I(9), I(9), I(9), I(9)], X(1), 1)
    assert_eq(X(0), X(1))

    # Boxed element shared across copies
    b.move(I(3), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "duplicate")
    make_list([Y(0), Y(0), Y(0)], X(1), 1)
    assert_eq(X(0), X(1))

    # Non-tail bif2 for lists:duplicate/2
    b.bif2(0, "lists", "duplicate", I(3), A("q"), X(0))
    make_list([A("q"), A("q"), A("q")], X(1), 1)
    assert_eq(X(0), X(1))

    # --- lists:sublist/2 ---
    b.move(NIL(), X(0)); b.move(I(0), X(1))
    b.call_ext(2, "lists", "sublist")
    assert_eq(X(0), NIL())

    b.move(NIL(), X(0)); b.move(I(5), X(1))
    b.call_ext(2, "lists", "sublist")
    assert_eq(X(0), NIL())

    # Save [10, 20, 30, 40] in Y(1)
    make_list([I(10), I(20), I(30), I(40)], X(0), 0)
    b.move(X(0), Y(1))

    b.move(Y(1), X(0)); b.move(I(0), X(1))
    b.call_ext(2, "lists", "sublist")
    assert_eq(X(0), NIL())

    b.move(Y(1), X(0)); b.move(I(2), X(1))
    b.call_ext(2, "lists", "sublist")
    make_list([I(10), I(20)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(Y(1), X(0)); b.move(I(4), X(1))
    b.call_ext(2, "lists", "sublist")
    assert_eq(X(0), Y(1))

    b.move(Y(1), X(0)); b.move(I(99), X(1))
    b.call_ext(2, "lists", "sublist")
    assert_eq(X(0), Y(1))

    b.move(Y(1), X(0)); b.move(I(SMALL_MAX), X(1))
    b.call_ext(2, "lists", "sublist")
    assert_eq(X(0), Y(1))

    # Improper tail tolerance matching OTP lists:sublist/2
    make_list([I(1), I(2)], X(0), 0, tail=A("bad"))
    b.move(X(0), Y(2))
    b.move(Y(2), X(0)); b.move(I(0), X(1))
    b.call_ext(2, "lists", "sublist")
    assert_eq(X(0), NIL())

    b.move(Y(2), X(0)); b.move(I(2), X(1))
    b.call_ext(2, "lists", "sublist")
    make_list([I(1), I(2)], X(1), 1)
    assert_eq(X(0), X(1))

    # Non-tail bif2 for lists:sublist/2
    b.bif2(0, "lists", "sublist", Y(1), I(3), X(0))
    make_list([I(10), I(20), I(30)], X(1), 1)
    assert_eq(X(0), X(1))

    # --- lists:sublist/3 ---
    b.move(Y(1), X(0)); b.move(I(1), X(1)); b.move(I(2), X(2))
    b.call_ext(3, "lists", "sublist")
    make_list([I(10), I(20)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(Y(1), X(0)); b.move(I(2), X(1)); b.move(I(2), X(2))
    b.call_ext(3, "lists", "sublist")
    make_list([I(20), I(30)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(Y(1), X(0)); b.move(I(3), X(1)); b.move(I(10), X(2))
    b.call_ext(3, "lists", "sublist")
    make_list([I(30), I(40)], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(Y(1), X(0)); b.move(I(4), X(1)); b.move(I(0), X(2))
    b.call_ext(3, "lists", "sublist")
    assert_eq(X(0), NIL())

    b.move(Y(1), X(0)); b.move(I(5), X(1)); b.move(I(2), X(2))
    b.call_ext(3, "lists", "sublist")
    assert_eq(X(0), NIL())

    b.move(Y(1), X(0)); b.move(I(SMALL_MAX), X(1)); b.move(I(5), X(2))
    b.call_ext(3, "lists", "sublist")
    assert_eq(X(0), NIL())

    b.move(Y(1), X(0)); b.move(I(2), X(1)); b.move(I(SMALL_MAX), X(2))
    b.call_ext(3, "lists", "sublist")
    make_list([I(20), I(30), I(40)], X(1), 1)
    assert_eq(X(0), X(1))

    # Exact OTP sublist([], S, _L) when S >= 2 -> []
    b.move(NIL(), X(0)); b.move(I(5), X(1)); b.move(A("foo"), X(2))
    b.call_ext(3, "lists", "sublist")
    assert_eq(X(0), NIL())

    b.move(Y(1), X(0)); b.move(I(6), X(1)); b.move(I(-1), X(2))
    b.call_ext(3, "lists", "sublist")
    assert_eq(X(0), NIL())

    # Improper tail tolerance in sublist/3
    b.move(Y(2), X(0)); b.move(I(2), X(1)); b.move(I(0), X(2))
    b.call_ext(3, "lists", "sublist")
    assert_eq(X(0), NIL())

    b.move(Y(2), X(0)); b.move(I(2), X(1)); b.move(I(1), X(2))
    b.call_ext(3, "lists", "sublist")
    make_list([I(2)], X(1), 1)
    assert_eq(X(0), X(1))

    # Non-tail gc_bif3 for lists:sublist/3
    b.gc_bif3(0, 0, "lists", "sublist", Y(1), I(2), I(3), X(0))
    make_list([I(20), I(30), I(40)], X(1), 1)
    assert_eq(X(0), X(1))

    # --- lists:droplast/1 ---
    make_list([I(99)], X(0), 0)
    b.call_ext(1, "lists", "droplast")
    assert_eq(X(0), NIL())

    b.move(Y(1), X(0))
    b.call_ext(1, "lists", "droplast")
    make_list([I(10), I(20), I(30)], X(1), 1)
    assert_eq(X(0), X(1))

    # Verify Y(1) immutability
    make_list([I(10), I(20), I(30), I(40)], X(1), 0)
    assert_eq(Y(1), X(1))

    # Non-tail bif1 for lists:droplast/1
    b.bif1(0, "lists", "droplast", Y(1), X(0))
    make_list([I(10), I(20), I(30)], X(1), 1)
    assert_eq(X(0), X(1))

    # --- maps:from_keys/2 ---
    b.move(NIL(), X(0)); b.move(I(7), X(1))
    b.call_ext(2, "maps", "from_keys")
    b.call_ext(1, "maps", "size")
    assert_eq(X(0), I(0))

    # Dedup keys [a, b, a, c, b] -> #{a => 42, b => 42, c => 42}
    make_list([A("a"), A("b"), A("a"), A("c"), A("b")], X(0), 0)
    b.move(I(42), X(1))
    b.call_ext(2, "maps", "from_keys")
    b.move(X(0), Y(3))
    b.move(Y(3), X(0))
    b.call_ext(1, "maps", "size")
    assert_eq(X(0), I(3))

    # Key order matches maps:from_list/1 / insertion order: [a, b, c]
    b.move(Y(3), X(0))
    b.call_ext(1, "maps", "keys")
    make_list([A("a"), A("b"), A("c")], X(1), 1)
    assert_eq(X(0), X(1))

    b.move(A("b"), X(0)); b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    assert_eq(X(0), I(42))

    # Compare equality against maps:from_list/1
    make_tuple([A("a"), I(42)], X(0), 0)
    make_tuple([A("b"), I(42)], X(1), 1)
    make_tuple([A("c"), I(42)], X(2), 2)
    make_list([X(0), X(1), X(2)], X(3), 3)
    b.move(X(3), X(0))
    b.call_ext(1, "maps", "from_list")
    assert_eq(X(0), Y(3))

    # Exact 32 unique keys + duplicates (>32 list items total, 32 unique -> OK)
    b.move(I(1), X(0)); b.move(I(32), X(1))
    b.call_ext(2, "lists", "seq")
    make_list([I(1), I(5), I(10), I(32)], X(1), 1)
    b.call_ext(2, "lists", "append")
    b.move(I(9), X(1))
    b.call_ext(2, "maps", "from_keys")
    b.move(X(0), Y(3))
    b.move(Y(3), X(0))
    b.call_ext(1, "maps", "size")
    assert_eq(X(0), I(32))
    b.move(I(32), X(0)); b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    assert_eq(X(0), I(9))

    # Boxed key and boxed value via non-tail bif2
    make_list([Y(0), I(1)], X(1), 0)
    b.bif2(0, "maps", "from_keys", X(1), Y(0), X(0))
    b.move(X(0), Y(3))
    b.move(Y(0), X(0)); b.move(Y(3), X(1))
    b.call_ext(2, "maps", "get")
    assert_eq(X(0), Y(0))

    # Round-trip composition
    b.move(I(5), X(0)); b.move(I(10), X(1))
    b.call_ext(2, "lists", "duplicate")
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(50))

    b.move(I(1), X(0)); b.move(I(10), X(1))
    b.call_ext(2, "lists", "seq")
    b.call_ext(1, "lists", "droplast")
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(45))

    b.move(I(1), X(0)); b.move(I(10), X(1))
    b.call_ext(2, "lists", "seq")
    b.move(I(4), X(1)); b.move(I(3), X(2))
    b.call_ext(3, "lists", "sublist")
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(15))

    b.move(I(10), X(0)); b.move(A("k"), X(1))
    b.call_ext(2, "lists", "duplicate")
    b.move(I(7), X(1))
    b.call_ext(2, "maps", "from_keys")
    b.call_ext(1, "maps", "size")
    assert_eq(X(0), I(1))

    make_tuple([A("ok"), I(1818)], X(0), 0)
    b.deallocate(4); b.ret()

    # grow_main() -> {ok, 1899} (forces GC + dynamic growth 3p->4p+ + exit shrink)
    b.label(10); b.func_info("grow_main", 0); b.label(11)
    b.allocate(2, 0)
    make_tuple([A("box"), I(1899)], X(0), 0)
    b.move(X(0), Y(0))
    b.move(I(160), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "duplicate")
    b.move(X(0), Y(1))
    b.move(Y(1), X(0)); b.move(I(20), X(1)); b.move(I(120), X(2))
    b.call_ext(3, "lists", "sublist")
    b.call_ext(1, "lists", "droplast")
    b.call_ext(1, "erlang", "length")
    assert_eq(X(0), I(119))
    b.move(I(1), X(0)); b.move(I(20), X(1))
    b.call_ext(2, "lists", "seq")
    b.move(Y(0), X(1))
    b.call_ext(2, "maps", "from_keys")
    b.move(X(0), X(1)); b.move(I(20), X(0))
    b.call_ext(2, "maps", "get")
    assert_eq(X(0), Y(0))
    b.get_tuple_element(Y(0), 1, X(1))
    make_tuple([A("ok"), X(1)], X(0), 2)
    b.deallocate(2); b.ret()

    # badarg_case(1..15) -> {badarg, Trace}
    b.label(30); b.func_info("badarg_case", 1); b.label(31)
    b.select_val(
        X(0), 220,
        [(I(i), 31 + i) for i in range(1, 16)]
    )
    # lists:sum/1 badarg
    b.label(32); b.move(A("atom"), X(0)); b.call_ext_only(1, "lists", "sum")
    b.label(33); b.move(I(7), X(0)); b.call_ext_only(1, "lists", "sum")
    b.label(34); make_tuple([I(1)], X(0), 0); b.call_ext_only(1, "lists", "sum")
    b.label(35); make_list([I(1)], X(0), 0, tail=I(2)); b.call_ext_only(1, "lists", "sum")
    b.label(36); make_list([A("a")], X(0), 0); b.call_ext_only(1, "lists", "sum")
    b.label(37); make_list([I(1), A("b"), I(3)], X(0), 0); b.call_ext_only(1, "lists", "sum")
    b.label(38); make_list([NIL()], X(0), 0); b.call_ext_only(1, "lists", "sum")
    b.label(39); make_tuple([I(1)], X(1), 0); make_list([X(1)], X(0), 2); b.call_ext_only(1, "lists", "sum")
    b.label(40); b.allocate(1, 0); make_list([I(1), A("x")], X(1), 0); b.bif1(0, "lists", "sum", X(1), X(0)); b.deallocate(1); b.ret()
    # maps:from_keys/2 badarg
    b.label(41); b.move(A("atom"), X(0)); b.move(I(1), X(1)); b.call_ext_only(2, "maps", "from_keys")
    b.label(42); b.move(I(9), X(0)); b.move(I(1), X(1)); b.call_ext_only(2, "maps", "from_keys")
    b.label(43)
    b.allocate(1, 0)
    b.move(NIL(), X(0)); b.move(I(1), X(1)); b.call_ext(2, "maps", "from_keys")
    b.move(I(1), X(1)); b.call_ext(2, "maps", "from_keys")
    b.deallocate(1); b.ret()
    b.label(44); make_list([A("a")], X(0), 0, tail=A("b")); b.move(I(1), X(1)); b.call_ext_only(2, "maps", "from_keys")
    # >32 unique keys ending in improper tail -> badarg takes precedence over system_limit
    b.label(45)
    b.allocate(1, 0)
    b.move(I(1), X(0)); b.move(I(33), X(1)); b.call_ext(2, "lists", "seq")
    b.move(X(0), Y(0))
    make_list([I(99)], X(1), 0, tail=A("bad"))
    b.move(Y(0), X(0)); b.call_ext(2, "lists", "append")
    b.move(I(1), X(1)); b.call_ext(2, "maps", "from_keys")
    b.deallocate(1); b.ret()
    b.label(46); b.allocate(1, 0); b.bif2(0, "maps", "from_keys", A("bad"), I(1), X(0)); b.deallocate(1); b.ret()

    # system_limit_case(1..2) -> {system_limit, Trace}
    b.label(50); b.func_info("system_limit_case", 1); b.label(51)
    b.select_val(X(0), 220, [(I(1), 52), (I(2), 53)])
    b.label(52)
    b.allocate(1, 0)
    b.move(I(1), X(0)); b.move(I(33), X(1)); b.call_ext(2, "lists", "seq")
    b.move(I(1), X(1)); b.call_ext(2, "maps", "from_keys")
    b.deallocate(1); b.ret()
    b.label(53)
    b.allocate(1, 0)
    b.move(I(1), X(0)); b.move(I(33), X(1)); b.call_ext(2, "lists", "seq")
    b.bif2(0, "maps", "from_keys", X(0), I(1), X(0))
    b.deallocate(1); b.ret()

    # fc_case(1..28) -> {function_clause, Trace}
    b.label(70); b.func_info("fc_case", 1); b.label(71)
    b.select_val(
        X(0), 220,
        [(I(i), 71 + i) for i in range(1, 29)]
    )
    # duplicate/2
    b.label(72); b.move(I(-1), X(0)); b.move(A("a"), X(1)); b.call_ext_only(2, "lists", "duplicate")
    b.label(73); b.move(A("n"), X(0)); b.move(A("a"), X(1)); b.call_ext_only(2, "lists", "duplicate")
    b.label(74); b.allocate(1, 0); b.bif2(0, "lists", "duplicate", I(-2), A("a"), X(0)); b.deallocate(1); b.ret()
    b.label(75); b.allocate(1, 0); b.bif2(0, "lists", "duplicate", A("foo"), I(1), X(0)); b.deallocate(1); b.ret()
    # sublist/2
    b.label(76); make_list([I(1)], X(0), 0); b.move(I(-1), X(1)); b.call_ext_only(2, "lists", "sublist")
    b.label(77); make_list([I(1)], X(0), 0); b.move(A("a"), X(1)); b.call_ext_only(2, "lists", "sublist")
    b.label(78); b.move(A("bad"), X(0)); b.move(I(1), X(1)); b.call_ext_only(2, "lists", "sublist")
    b.label(79); b.move(I(9), X(0)); b.move(I(0), X(1)); b.call_ext_only(2, "lists", "sublist")
    b.label(80); b.move(A("bad"), X(0)); b.move(I(0), X(1)); b.call_ext_only(2, "lists", "sublist")
    b.label(81); make_list([I(1), I(2)], X(0), 0, tail=A("bad")); b.move(I(3), X(1)); b.call_ext_only(2, "lists", "sublist")
    b.label(82); b.allocate(1, 0); b.bif2(0, "lists", "sublist", NIL(), I(-1), X(0)); b.deallocate(1); b.ret()
    b.label(83); b.allocate(1, 0); b.bif2(0, "lists", "sublist", A("foo"), I(0), X(0)); b.deallocate(1); b.ret()
    # sublist/3
    b.label(84); make_list([I(1)], X(0), 0); b.move(I(0), X(1)); b.move(I(1), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(85); make_list([I(1)], X(0), 0); b.move(I(-1), X(1)); b.move(I(1), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(86); make_list([I(1)], X(0), 0); b.move(A("s"), X(1)); b.move(I(1), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(87); make_list([I(1)], X(0), 0); b.move(I(1), X(1)); b.move(I(-1), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(88); make_list([I(1)], X(0), 0); b.move(I(1), X(1)); b.move(A("l"), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(89); make_list([I(1), I(2)], X(0), 0); b.move(I(2), X(1)); b.move(I(-1), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(90); make_list([I(1)], X(0), 0); b.move(I(2), X(1)); b.move(A("foo"), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(91); b.move(A("bad"), X(0)); b.move(I(1), X(1)); b.move(I(0), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(92); b.move(A("bad"), X(0)); b.move(I(2), X(1)); b.move(I(0), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(93); make_list([I(1)], X(0), 0, tail=A("bad")); b.move(I(3), X(1)); b.move(I(0), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(94); make_list([I(1), I(2)], X(0), 0, tail=A("bad")); b.move(I(2), X(1)); b.move(I(2), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(95); b.allocate(1, 0); b.gc_bif3(0, 0, "lists", "sublist", NIL(), I(0), I(1), X(0)); b.deallocate(1); b.ret()
    # droplast/1
    b.label(96); b.move(NIL(), X(0)); b.call_ext_only(1, "lists", "droplast")
    b.label(97); b.move(A("bad"), X(0)); b.call_ext_only(1, "lists", "droplast")
    b.label(98); make_list([I(1)], X(0), 0, tail=A("bad")); b.call_ext_only(1, "lists", "droplast")
    b.label(99); b.allocate(1, 0); b.bif1(0, "lists", "droplast", NIL(), X(0)); b.deallocate(1); b.ret()

    # cycle_case(CyclicList, 1..6)
    b.label(110); b.func_info("cycle_case", 2); b.label(111)
    b.select_val(X(1), 220, [(I(i), 111 + i) for i in range(1, 7)])
    b.label(112); b.call_ext_only(1, "lists", "sum")
    b.label(113); b.move(I(1), X(1)); b.call_ext_only(2, "maps", "from_keys")
    b.label(114); b.move(I(10), X(1)); b.call_ext_only(2, "lists", "sublist")
    b.label(115); b.move(I(10), X(1)); b.move(I(1), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(116); b.move(I(1), X(1)); b.move(I(10), X(2)); b.call_ext_only(3, "lists", "sublist")
    b.label(117); b.call_ext_only(1, "lists", "droplast")

    # heap_limit_case(1..5) under tight 3-page cap
    b.label(130); b.func_info("heap_limit_case", 1); b.label(131)
    b.select_val(X(0), 220, [(I(i), 131 + i) for i in range(1, 6)])
    b.label(132); b.move(I(300), X(0)); b.move(A("a"), X(1)); b.call_ext_only(2, "lists", "duplicate")
    b.label(133); b.move(I(SMALL_MAX), X(0)); b.move(A("a"), X(1)); b.call_ext_only(2, "lists", "duplicate")
    b.label(134)
    b.allocate(1, 0)
    b.move(I(1), X(0)); b.move(I(180), X(1)); b.call_ext(2, "lists", "seq")
    b.move(I(180), X(1)); b.call_ext(2, "lists", "sublist")
    b.deallocate(1); b.ret()
    b.label(135)
    b.allocate(1, 0)
    b.move(I(1), X(0)); b.move(I(180), X(1)); b.call_ext(2, "lists", "seq")
    b.move(I(2), X(1)); b.move(I(179), X(2)); b.call_ext(3, "lists", "sublist")
    b.deallocate(1); b.ret()
    b.label(136)
    b.allocate(1, 0)
    b.move(I(1), X(0)); b.move(I(180), X(1)); b.call_ext(2, "lists", "seq")
    b.call_ext(1, "lists", "droplast")
    b.deallocate(1); b.ret()

    # unknown_case(1..10) -> cap_denied
    b.label(150); b.func_info("unknown_case", 1); b.label(151)
    b.select_val(X(0), 220, [(I(i), 151 + i) for i in range(1, 11)])
    b.label(152); b.call_ext_only(0, "lists", "sum")
    b.label(153); b.move(NIL(), X(0)); b.move(I(0), X(1)); b.call_ext_only(2, "lists", "sum")
    b.label(154); b.move(I(1), X(0)); b.call_ext_only(1, "lists", "duplicate")
    b.label(155); b.move(I(1), X(0)); b.move(A("a"), X(1)); b.move(A("b"), X(2)); b.call_ext_only(3, "lists", "duplicate")
    b.label(156); b.move(NIL(), X(0)); b.call_ext_only(1, "lists", "sublist")
    b.label(157); b.move(NIL(), X(0)); b.move(I(1), X(1)); b.move(I(1), X(2)); b.move(I(0), X(3)); b.call_ext_only(4, "lists", "sublist")
    b.label(158); b.call_ext_only(0, "lists", "droplast")
    b.label(159); b.move(NIL(), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "droplast")
    b.label(160); b.move(NIL(), X(0)); b.call_ext_only(1, "maps", "from_keys")
    b.label(161); b.move(NIL(), X(0)); b.move(I(1), X(1)); b.move(I(2), X(2)); b.call_ext_only(3, "maps", "from_keys")

    # Tail-position wrappers
    b.label(170); b.func_info("tail_sum", 1); b.label(171); b.call_ext_only(1, "lists", "sum")
    b.label(172); b.func_info("tail_dup", 2); b.label(173); b.call_ext_only(2, "lists", "duplicate")
    b.label(174); b.func_info("tail_sub2", 2); b.label(175); b.call_ext_only(2, "lists", "sublist")
    b.label(176); b.func_info("tail_sub3", 3); b.label(177); b.call_ext_only(3, "lists", "sublist")
    b.label(178); b.func_info("tail_drop", 1); b.label(179); b.call_ext_only(1, "lists", "droplast")

    # Assert trap
    b.label(220)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w19_sort() -> bytes:
    """Wave 19: iterative OTP term_cmp + lists:{sort/1, usort/1}."""
    b = BeamBuilder("w19_sort")
    A = b.A
    b.export("main", 0, 2)
    b.export("grow_main", 0, 11)
    b.export("badarg_case", 1, 31)
    b.export("cycle_case", 2, 51)
    b.export("heap_limit_case", 1, 71)
    b.export("unknown_case", 1, 91)
    b.export("tail_sort", 1, 111)
    b.export("tail_usort", 1, 113)

    f_ok = b.fun_entry("-main/0-fun-0-", 0, 131, 0, old_uniq=1901)

    lit_empty_map = b.lit({})
    lit_bin_empty = b.lit(b"")
    lit_bin_0 = b.lit(b"\x00")
    lit_bin_01 = b.lit(b"\x00\x01")
    lit_bin_1 = b.lit(b"\x01")
    lit_bin_ff = b.lit(b"\xff")

    def make_list(elems: List[Op], dst: Op, live: int, tail: Op | None = None) -> None:
        if tail is None:
            b.move(NIL(), dst)
        else:
            b.move(tail, dst)
        if not elems:
            return
        b.test_heap(2 * len(elems), live)
        for e in reversed(elems):
            b.put_list(e, dst, dst)

    def make_tuple(elems: List[Op], dst: Op, live: int) -> None:
        b.test_heap(len(elems) + 1, live)
        b.put_tuple2(dst, elems)

    def assert_eq(got: Op, exp: Op) -> None:
        b.is_eq_exact(220, got, exp)

    SMALL_MIN = -(1 << 60)
    SMALL_MAX = (1 << 60) - 1

    # main() -> {ok, 1919}
    b.label(1); b.func_info("main", 0); b.label(2)
    b.allocate(6, 0)
    b.init_yregs([Y(0), Y(1), Y(2), Y(3), Y(4), Y(5)])

    # 1. Empty and singleton lists
    b.move(NIL(), X(0))
    b.call_ext(1, "lists", "sort")
    assert_eq(X(0), NIL())

    b.move(NIL(), X(0))
    b.call_ext(1, "lists", "usort")
    assert_eq(X(0), NIL())

    make_list([I(42)], X(0), 0)
    b.call_ext(1, "lists", "sort")
    make_list([I(42)], X(1), 1)
    assert_eq(X(0), X(1))

    make_list([I(42)], X(0), 0)
    b.call_ext(1, "lists", "usort")
    make_list([I(42)], X(1), 1)
    assert_eq(X(0), X(1))

    # 2. Integer sorting incl. negatives, duplicates, 61-bit extremes
    make_list([I(3), I(-1), I(SMALL_MAX), I(0), I(SMALL_MIN), I(3), I(1), I(-1)], X(0), 0)
    b.call_ext(1, "lists", "sort")
    make_list([I(SMALL_MIN), I(-1), I(-1), I(0), I(1), I(3), I(3), I(SMALL_MAX)], X(1), 1)
    assert_eq(X(0), X(1))

    make_list([I(3), I(-1), I(SMALL_MAX), I(0), I(SMALL_MIN), I(3), I(1), I(-1)], X(0), 0)
    b.call_ext(1, "lists", "usort")
    make_list([I(SMALL_MIN), I(-1), I(0), I(1), I(3), I(SMALL_MAX)], X(1), 1)
    assert_eq(X(0), X(1))

    # 3. Non-tail bif1 for lists:sort/1 and lists:usort/1
    make_list([I(9), I(2), I(5), I(2)], X(1), 0)
    b.bif1(0, "lists", "sort", X(1), X(0))
    make_list([I(2), I(2), I(5), I(9)], X(1), 1)
    assert_eq(X(0), X(1))

    make_list([I(9), I(2), I(5), I(2)], X(1), 0)
    b.bif1(0, "lists", "usort", X(1), X(0))
    make_list([I(2), I(5), I(9)], X(1), 1)
    assert_eq(X(0), X(1))

    # 4. Atoms lexicographically ('' < a < ab < b < z)
    make_list([A("z"), A("ab"), A(""), A("b"), A("a"), A("ab")], X(0), 0)
    b.call_ext(1, "lists", "sort")
    make_list([A(""), A("a"), A("ab"), A("ab"), A("b"), A("z")], X(1), 1)
    assert_eq(X(0), X(1))

    make_list([A("z"), A("ab"), A(""), A("b"), A("a"), A("ab")], X(0), 0)
    b.call_ext(1, "lists", "usort")
    make_list([A(""), A("a"), A("ab"), A("b"), A("z")], X(1), 1)
    assert_eq(X(0), X(1))

    # 5. Binaries lexicographically (<<>> < <<0>> < <<0,1>> < <<1>> < <<255>>)
    make_list([lit_bin_ff, lit_bin_01, lit_bin_empty, lit_bin_1, lit_bin_0, lit_bin_01], X(0), 0)
    b.call_ext(1, "lists", "usort")
    make_list([lit_bin_empty, lit_bin_0, lit_bin_01, lit_bin_1, lit_bin_ff], X(1), 1)
    assert_eq(X(0), X(1))

    # 6. Map ordering: size first, then sorted keys BEFORE values
    # #{a => 2, b => 1} < #{a => 1, c => 0} < #{a => 1, b => 2, c => 3}
    b.put_map_assoc(0, lit_empty_map, Y(0), 0, [(A("a"), I(2)), (A("b"), I(1))])
    b.put_map_assoc(0, lit_empty_map, Y(1), 0, [(A("a"), I(1)), (A("c"), I(0))])
    b.put_map_assoc(0, lit_empty_map, Y(2), 0, [(A("a"), I(1)), (A("b"), I(2)), (A("c"), I(3))])
    b.put_map_assoc(0, lit_empty_map, Y(3), 0, [(A("b"), I(1)), (A("a"), I(2))]) # equal to Y(0)
    make_list([Y(2), Y(1), Y(3), lit_empty_map, Y(0)], X(0), 0)
    b.call_ext(1, "lists", "usort")
    make_list([lit_empty_map, Y(0), Y(1), Y(2)], X(1), 1)
    assert_eq(X(0), X(1))

    # Nested map keys with different insertion order deduplicate in usort
    b.put_map_assoc(0, lit_empty_map, X(1), 0, [(A("a"), I(1)), (A("b"), I(2))])
    b.put_map_assoc(0, lit_empty_map, Y(0), 1, [(X(1), A("x"))])
    b.put_map_assoc(0, lit_empty_map, X(1), 0, [(A("b"), I(2)), (A("a"), I(1))])
    b.put_map_assoc(0, lit_empty_map, Y(1), 1, [(X(1), A("x"))])
    b.put_map_assoc(0, lit_empty_map, X(1), 0, [(A("a"), I(1))])
    b.put_map_assoc(0, lit_empty_map, Y(2), 1, [(X(1), A("y"))])
    make_list([Y(0), Y(1), Y(2)], X(0), 0)
    b.call_ext(1, "lists", "usort")
    make_list([Y(2), Y(0)], X(1), 1)
    assert_eq(X(0), X(1))

    # 7. Full OTP cross-type ordering:
    # number < atom < ref < fun < pid < tuple < map < nil < list < bitstring
    b.bif0("erlang", "self", Y(2))
    b.move(A("process"), X(0)); b.move(Y(2), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(0))
    b.make_fun3(f_ok, Y(1), [])
    make_tuple([], Y(3), 0)
    make_tuple([I(2), I(2)], Y(4), 0)
    make_tuple([I(0), I(0), I(0)], Y(5), 0)
    make_list([I(1)], X(2), 0)
    make_list([
        lit_bin_empty, X(2), NIL(), lit_empty_map, Y(5), Y(4), Y(3),
        Y(2), Y(1), Y(0), A("a"), I(999),
        A("a"), I(999), Y(0)
    ], X(0), 3)
    b.call_ext(1, "lists", "usort")
    make_list([I(1)], X(2), 1)
    make_list([
        I(999), A("a"), Y(0), Y(1), Y(2), Y(3), Y(4), Y(5),
        lit_empty_map, NIL(), X(2), lit_bin_empty
    ], X(1), 3)
    assert_eq(X(0), X(1))

    # 8. Improper lists as elements of a proper outer list:
    # [1|1] < [1|2] < [1|a] < [1] < [1,2]
    make_list([I(1)], Y(0), 0, tail=I(1))
    make_list([I(1)], Y(1), 0, tail=I(2))
    make_list([I(1)], Y(2), 0, tail=A("a"))
    make_list([I(1)], Y(3), 0)
    make_list([I(1), I(2)], Y(4), 0)
    make_list([Y(4), Y(2), Y(3), Y(1), Y(0)], X(0), 0)
    b.call_ext(1, "lists", "sort")
    make_list([Y(0), Y(1), Y(2), Y(3), Y(4)], X(1), 1)
    assert_eq(X(0), X(1))

    make_tuple([A("ok"), I(1919)], X(0), 0)
    b.deallocate(6)
    b.ret()

    # grow_main() -> {ok, 1999} (forces GC + arena growth 3p -> 4p+ + exit shrink)
    b.label(10); b.func_info("grow_main", 0); b.label(11)
    b.allocate(1, 0)
    b.move(I(200), X(0)); b.move(I(1), X(1)); b.move(I(-1), X(2))
    b.call_ext(3, "lists", "seq")
    b.move(X(0), Y(0))
    b.call_ext(1, "lists", "sort")
    b.move(Y(0), X(0))
    b.call_ext(1, "lists", "usort")
    b.call_ext(1, "lists", "sum")
    assert_eq(X(0), I(20100)) # 200 * 201 / 2
    make_tuple([A("ok"), I(1999)], X(0), 0)
    b.deallocate(1)
    b.ret()

    # badarg_case(1..8)
    b.label(30); b.func_info("badarg_case", 1); b.label(31)
    b.select_val(X(0), 220, [
        (I(1), 32), (I(2), 33), (I(3), 34), (I(4), 35),
        (I(5), 36), (I(6), 37), (I(7), 38), (I(8), 39),
    ])
    b.label(32); b.move(A("bad"), X(0)); b.call_ext_only(1, "lists", "sort")
    b.label(33); b.move(I(42), X(0)); b.call_ext_only(1, "lists", "sort")
    b.label(34); make_list([I(1)], X(0), 0, tail=I(2)); b.call_ext_only(1, "lists", "sort")
    b.label(35); make_list([I(1), I(2)], X(0), 0, tail=A("bad")); b.call_ext_only(1, "lists", "sort")
    b.label(36); b.move(A("bad"), X(0)); b.call_ext_only(1, "lists", "usort")
    b.label(37); make_list([I(1)], X(0), 0, tail=I(2)); b.call_ext_only(1, "lists", "usort")
    b.label(38); b.move(A("bad"), X(1)); b.bif1(0, "lists", "sort", X(1), X(0)); b.ret()
    b.label(39); make_list([I(1)], X(1), 0, tail=I(2)); b.bif1(0, "lists", "usort", X(1), X(0)); b.ret()

    # cycle_case(Term, Id) (host injects cyclic Term into X(0))
    b.label(50); b.func_info("cycle_case", 2); b.label(51)
    b.select_val(X(1), 220, [
        (I(1), 52), (I(2), 53), (I(3), 54), (I(4), 55), (I(5), 56), (I(6), 57),
    ])
    b.label(52); b.call_ext_only(1, "lists", "sort")
    b.label(53); b.call_ext_only(1, "lists", "usort")
    b.label(54); b.call_ext_only(1, "lists", "sort")
    b.label(55); b.call_ext_only(1, "lists", "usort")
    b.label(56); b.call_ext_only(1, "lists", "sort")
    b.label(57); b.call_ext_only(1, "lists", "usort")

    # heap_limit_case(1..2) under tight 3-page cap (512 words)
    b.label(70); b.func_info("heap_limit_case", 1); b.label(71)
    b.select_val(X(0), 220, [(I(1), 72), (I(2), 73)])
    b.label(72)
    b.allocate(0, 0)
    b.move(I(200), X(0)); b.move(I(1), X(1)); b.move(I(-1), X(2))
    b.call_ext(3, "lists", "seq")
    b.call_ext(1, "lists", "sort")
    b.deallocate(0); b.ret()
    b.label(73)
    b.allocate(0, 0)
    b.move(I(200), X(0)); b.move(I(1), X(1)); b.move(I(-1), X(2))
    b.call_ext(3, "lists", "seq")
    b.call_ext(1, "lists", "usort")
    b.deallocate(0); b.ret()

    # unknown_case(1..4) -> cap_denied
    b.label(90); b.func_info("unknown_case", 1); b.label(91)
    b.select_val(X(0), 220, [(I(1), 92), (I(2), 93), (I(3), 94), (I(4), 95)])
    b.label(92); b.move(NIL(), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "sort")
    b.label(93); b.move(NIL(), X(0)); b.move(NIL(), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "sort")
    b.label(94); b.move(NIL(), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "usort")
    b.label(95); b.move(NIL(), X(0)); b.move(NIL(), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "usort")

    # Zero-alloc / tail wrappers
    b.label(110); b.func_info("tail_sort", 1); b.label(111); b.call_ext_only(1, "lists", "sort")
    b.label(112); b.func_info("tail_usort", 1); b.label(113); b.call_ext_only(1, "lists", "usort")

    # Helper fun () -> ok
    b.label(130); b.func_info("-main/0-fun-0-", 0); b.label(131)
    b.move(A("ok"), X(0))
    b.ret()

    # Assert trap
    b.label(220)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w20_cmp_keysort() -> bytes:
    """Wave 20: beam_term_cmp in IS_LT/IS_GE and erlang:{<,>,=<,>=},
    erlang:make_ref/0, and lists:keysort/2."""
    b = BeamBuilder("w20_cmp_keysort")
    A = b.A
    for fn, arity, lbl in [
        ("main", 0, 2),
        ("grow_main", 0, 11),
        ("badarg_case", 1, 31),
        ("cycle_case", 2, 51),
        ("heap_limit_case", 0, 71),
        ("unknown_case", 1, 91),
        ("tail_make_ref", 0, 111),
        ("tail_keysort", 2, 113),
        ("tail_lt", 2, 115),
        ("tail_ge", 2, 117),
        ("tail_le", 2, 119),
        ("tail_gt", 2, 121),
        ("make_tuple_list", 2, 141),
        ("is_lt_lit_check", 1, 151),
        ("is_ge_lit_check", 1, 157),
        ("nonkey_cycle_ok", 1, 163),
    ]:
        b.export(fn, arity, lbl)

    f_ok = b.fun_entry("-main/0-fun-0-", 0, 131, 0, old_uniq=2001)
    lit_empty_map = b.lit({})
    lit_bin_empty = b.lit(b"")
    lit_bin_0 = b.lit(b"\x00")
    lit_bin_ff = b.lit(b"\xff")
    lit_tup_12 = b.lit((1, 2))
    lit_map_ab = b.lit({AtomRef("a"): 2, AtomRef("b"): 1})
    lit_map_ac = b.lit({AtomRef("a"): 1, AtomRef("c"): 0})
    lit_list_12 = b.lit([1, 2])

    def make_list(elems: List[Op], dst: Op, live: int, tail: Op | None = None) -> None:
        if tail is None:
            b.move(NIL(), dst)
        else:
            b.move(tail, dst)
        if not elems:
            return
        b.test_heap(2 * len(elems), live)
        for e in reversed(elems):
            b.put_list(e, dst, dst)

    def make_tuple(elems: List[Op], dst: Op, live: int) -> None:
        b.test_heap(len(elems) + 1, live)
        b.put_tuple2(dst, elems)

    def assert_eq(got: Op, exp: Op) -> None:
        b.is_eq_exact(220, got, exp)

    SMALL_MIN = -(1 << 60)
    SMALL_MAX = (1 << 60) - 1

    # main() -> {ok, 2020}
    b.label(1); b.func_info("main", 0); b.label(2)
    b.allocate(7, 0)

    # 1. erlang:make_ref/0 (call_ext & bif0) + monotonicity with monitor/2
    b.call_ext(0, "erlang", "make_ref")
    b.move(X(0), Y(0))  # R1
    b.is_reference(220, Y(0))

    b.bif0("erlang", "make_ref", Y(1))  # R2
    b.is_reference(220, Y(1))

    b.bif0("erlang", "self", Y(2))  # Self
    b.move(A("process"), X(0)); b.move(Y(2), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(3))  # M1
    b.is_reference(220, Y(3))

    b.call_ext(0, "erlang", "make_ref")
    b.move(X(0), Y(4))  # R3
    b.is_reference(220, Y(4))

    # R1 < R2 < M1 < R3 via is_lt, is_ge, and erlang:{<,>,=<,>=}
    b.is_lt(220, Y(0), Y(1))
    b.is_lt(220, Y(1), Y(3))
    b.is_lt(220, Y(3), Y(4))
    b.is_ge(220, Y(1), Y(0))
    b.is_ge(220, Y(0), Y(0))
    b.is_lt(200, Y(0), Y(0)); b.jump(220)
    b.label(200)
    b.is_lt(201, Y(1), Y(0)); b.jump(220)
    b.label(201)
    b.is_ge(202, Y(0), Y(1)); b.jump(220)
    b.label(202)
    b.is_ne_exact(220, Y(0), Y(1))
    b.is_ne_exact(220, Y(1), Y(3))
    b.is_ne_exact(220, Y(3), Y(4))

    # 2. Integer fast-path in is_lt / is_ge & erlang:{<,>,=<,>=}
    b.is_lt(220, I(SMALL_MIN), I(SMALL_MAX))
    b.is_ge(220, I(SMALL_MAX), I(SMALL_MIN))
    b.is_ge(220, I(-5), I(-5))
    b.is_lt(203, I(5), I(5)); b.jump(220)
    b.label(203)
    b.is_ge(204, I(-1), I(0)); b.jump(220)
    b.label(204)

    # 3. Full OTP cross-type ordering via IS_LT / IS_GE:
    # int < atom < ref < fun < pid < tuple < map < nil < list < binary
    b.make_fun3(f_ok, Y(5), [])
    b.is_lt(220, I(999), A("a"))
    b.is_lt(220, A("z"), Y(0))
    b.is_lt(220, Y(4), Y(5))
    b.is_lt(220, Y(5), Y(2))
    b.is_lt(220, Y(2), lit_tup_12)
    b.is_lt(220, lit_tup_12, lit_empty_map)
    b.is_lt(220, lit_empty_map, NIL())
    b.is_lt(220, NIL(), lit_list_12)
    b.is_lt(220, lit_list_12, lit_bin_empty)
    b.is_lt(220, lit_bin_empty, lit_bin_0)
    b.is_lt(220, lit_bin_0, lit_bin_ff)

    # Map keys-before-values via IS_LT / IS_GE on z=4 literals
    b.is_lt(220, lit_map_ab, lit_map_ac)
    b.is_ge(220, lit_map_ac, lit_map_ab)

    # Heap vs literal equality/order (insertion order independent)
    b.put_map_assoc(0, lit_empty_map, X(1), 0, [(A("b"), I(1)), (A("a"), I(2))])
    b.is_ge(220, X(1), lit_map_ab)
    b.is_ge(220, lit_map_ab, X(1))
    b.is_lt(205, X(1), lit_map_ab); b.jump(220)
    b.label(205)

    # 4. erlang:{<,>,=<,>=} via call_ext and bif2
    b.move(I(1), X(0)); b.move(A("a"), X(1))
    b.call_ext(2, "erlang", "<"); assert_eq(X(0), A("true"))
    b.move(A("a"), X(0)); b.move(I(1), X(1))
    b.call_ext(2, "erlang", "<"); assert_eq(X(0), A("false"))
    b.move(A("b"), X(0)); b.move(A("a"), X(1))
    b.call_ext(2, "erlang", ">"); assert_eq(X(0), A("true"))
    b.move(A("a"), X(0)); b.move(A("b"), X(1))
    b.call_ext(2, "erlang", ">"); assert_eq(X(0), A("false"))

    b.put_map_assoc(0, lit_empty_map, X(1), 0, [(A("b"), I(1)), (A("a"), I(2))])
    b.bif2(0, "erlang", "=<", X(1), lit_map_ab, X(0)); assert_eq(X(0), A("true"))
    b.put_map_assoc(0, lit_empty_map, X(1), 0, [(A("b"), I(1)), (A("a"), I(2))])
    b.bif2(0, "erlang", ">=", X(1), lit_map_ab, X(0)); assert_eq(X(0), A("true"))
    b.put_map_assoc(0, lit_empty_map, X(1), 0, [(A("b"), I(1)), (A("a"), I(2))])
    b.bif2(0, "erlang", "<", X(1), lit_map_ab, X(0)); assert_eq(X(0), A("false"))
    b.put_map_assoc(0, lit_empty_map, X(1), 0, [(A("b"), I(1)), (A("a"), I(2))])
    b.bif2(0, "erlang", ">", X(1), lit_map_ab, X(0)); assert_eq(X(0), A("false"))

    b.bif2(0, "erlang", "<", lit_map_ab, lit_map_ac, X(0)); assert_eq(X(0), A("true"))
    b.bif2(0, "erlang", ">", lit_bin_ff, lit_list_12, X(0)); assert_eq(X(0), A("true"))
    b.bif2(0, "erlang", "=<", I(SMALL_MIN), I(SMALL_MAX), X(0)); assert_eq(X(0), A("true"))
    b.bif2(0, "erlang", ">=", I(SMALL_MIN), I(SMALL_MAX), X(0)); assert_eq(X(0), A("false"))

    # Tail-call wrappers for erlang:{<,>,=<,>=}
    b.move(Y(0), X(0)); b.move(Y(1), X(1)); b.call(2, 115); assert_eq(X(0), A("true"))
    b.move(Y(0), X(0)); b.move(Y(1), X(1)); b.call(2, 117); assert_eq(X(0), A("false"))
    b.move(Y(0), X(0)); b.move(Y(0), X(1)); b.call(2, 119); assert_eq(X(0), A("true"))
    b.move(Y(1), X(0)); b.move(Y(0), X(1)); b.call(2, 121); assert_eq(X(0), A("true"))

    # 5. lists:keysort/2
    # Empty & singleton (incl. non-tuple / short-tuple singleton matching OTP)
    b.move(I(1), X(0)); b.move(NIL(), X(1))
    b.call_ext(2, "lists", "keysort"); assert_eq(X(0), NIL())
    b.move(I(99), X(0)); b.move(NIL(), X(1))
    b.call_ext(2, "lists", "keysort"); assert_eq(X(0), NIL())

    make_tuple([A("a")], X(2), 0)
    make_list([X(2)], Y(6), 3)
    b.move(I(2), X(0)); b.move(Y(6), X(1))
    b.call_ext(2, "lists", "keysort"); assert_eq(X(0), Y(6))

    make_list([A("foo")], Y(6), 0)
    b.move(I(5), X(0)); b.move(Y(6), X(1))
    b.call_ext(2, "lists", "keysort"); assert_eq(X(0), Y(6))

    # Stable tie-preserving sort on keypos 2
    make_tuple([A("first"), I(2)], X(1), 0)
    make_tuple([A("second"), I(1)], X(2), 2)
    make_tuple([A("third"), I(2)], X(3), 3)
    make_tuple([A("fourth"), I(1)], X(4), 4)
    make_tuple([A("fifth"), I(2)], X(5), 5)
    make_list([X(1), X(2), X(3), X(4), X(5)], Y(6), 6)
    b.move(I(2), X(0)); b.move(Y(6), X(1))
    b.call_ext(2, "lists", "keysort")
    make_tuple([A("first"), I(2)], X(1), 1)
    make_tuple([A("second"), I(1)], X(2), 2)
    make_tuple([A("third"), I(2)], X(3), 3)
    make_tuple([A("fourth"), I(1)], X(4), 4)
    make_tuple([A("fifth"), I(2)], X(5), 5)
    make_list([X(2), X(4), X(1), X(3), X(5)], X(6), 6)
    assert_eq(X(0), X(6))

    # Verify original Y(6) is immutable
    b.get_list(Y(6), X(1), X(2))
    make_tuple([A("first"), I(2)], X(3), 2)
    assert_eq(X(1), X(3))

    # Mixed-arity tuples all >= keypos 2, via non-tail bif2
    make_tuple([A("a"), I(3), A("x")], X(1), 0)
    make_tuple([A("b"), I(1)], X(2), 2)
    make_tuple([A("c"), I(2), A("y"), I(9)], X(3), 3)
    make_list([X(1), X(2), X(3)], X(4), 4)
    b.bif2(0, "lists", "keysort", I(2), X(4), X(0))
    make_tuple([A("a"), I(3), A("x")], X(1), 1)
    make_tuple([A("b"), I(1)], X(2), 2)
    make_tuple([A("c"), I(2), A("y"), I(9)], X(3), 3)
    make_list([X(2), X(3), X(1)], X(5), 4)
    assert_eq(X(0), X(5))

    # Full OTP term ordering on keypos 1
    make_tuple([lit_bin_empty, I(7)], X(1), 0)
    make_tuple([NIL(), I(5)], X(2), 2)
    make_tuple([lit_empty_map, I(4)], X(3), 3)
    make_tuple([Y(0), I(6)], X(4), 4)
    make_tuple([A("a"), I(2)], X(5), 5)
    make_tuple([I(1), I(3)], X(6), 6)
    make_list([X(1), X(2), X(3), X(4), X(5), X(6)], X(0), 7)
    b.move(X(0), X(1)); b.move(I(1), X(0))
    b.call(2, 113)  # tail_keysort
    make_tuple([lit_bin_empty, I(7)], X(1), 1)
    make_tuple([NIL(), I(5)], X(2), 2)
    make_tuple([lit_empty_map, I(4)], X(3), 3)
    make_tuple([Y(0), I(6)], X(4), 4)
    make_tuple([A("a"), I(2)], X(5), 5)
    make_tuple([I(1), I(3)], X(6), 6)
    make_list([X(6), X(5), X(4), X(3), X(2), X(1)], X(7), 7)
    assert_eq(X(0), X(7))

    # Multi-key sort composition: keysort(2, ...) then keysort(1, ...)
    make_tuple([I(1), I(2)], X(1), 0)
    make_tuple([I(2), I(1)], X(2), 2)
    make_tuple([I(1), I(1)], X(3), 3)
    make_tuple([I(2), I(2)], X(4), 4)
    make_list([X(1), X(2), X(3), X(4)], X(5), 5)
    b.move(I(2), X(0)); b.move(X(5), X(1))
    b.call_ext(2, "lists", "keysort")
    b.move(X(0), X(1)); b.move(I(1), X(0))
    b.call_ext(2, "lists", "keysort")
    make_tuple([I(1), I(1)], X(1), 1)
    make_tuple([I(1), I(2)], X(2), 2)
    make_tuple([I(2), I(1)], X(3), 3)
    make_tuple([I(2), I(2)], X(4), 4)
    make_list([X(1), X(2), X(3), X(4)], X(5), 5)
    assert_eq(X(0), X(5))

    make_tuple([A("ok"), I(2020)], X(0), 0)
    b.deallocate(7)
    b.ret()

    # grow_main() -> {ok, 2099} (forces GC + arena growth 3p -> 4p+ + exit shrink)
    b.label(10); b.func_info("grow_main", 0); b.label(11)
    b.allocate(1, 0)
    b.move(I(100), X(0)); b.move(NIL(), X(1))
    b.call(2, 141)  # [{100, 1}, {99, 2}, ..., {1, 100}]
    b.move(X(0), Y(0))
    b.move(I(2), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "keysort")
    b.get_list(X(0), X(1), X(2))
    make_tuple([I(100), I(1)], X(3), 2)
    assert_eq(X(1), X(3))
    b.call_ext(1, "lists", "last")
    make_tuple([I(1), I(100)], X(3), 1)
    assert_eq(X(0), X(3))
    # Sort again on key 1 to verify head == {1, 100} and last == {100, 1}
    b.move(I(1), X(0)); b.move(Y(0), X(1))
    b.call_ext(2, "lists", "keysort")
    b.get_list(X(0), X(1), X(2))
    make_tuple([I(1), I(100)], X(3), 2)
    assert_eq(X(1), X(3))
    b.call_ext(1, "lists", "last")
    make_tuple([I(100), I(1)], X(3), 1)
    assert_eq(X(0), X(3))
    make_tuple([A("ok"), I(2099)], X(0), 0)
    b.deallocate(1)
    b.ret()

    # badarg_case(1..14)
    b.label(30); b.func_info("badarg_case", 1); b.label(31)
    b.select_val(X(0), 220, [(I(i), 31 + i) for i in range(1, 15)])
    b.label(32); b.move(I(0), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "keysort")
    b.label(33); make_tuple([A("a"), I(1)], X(2), 0); make_list([X(2)], X(1), 3); b.move(I(-1), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(34); make_tuple([A("a"), I(1)], X(2), 0); make_list([X(2)], X(1), 3); b.move(A("a"), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(35); b.move(I(1), X(0)); b.move(A("bad"), X(1)); b.call_ext_only(2, "lists", "keysort")
    b.label(36); make_tuple([A("a")], X(2), 0); make_list([X(2)], X(1), 3, tail=A("bad")); b.move(I(1), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(37); make_tuple([A("a"), I(1)], X(2), 0); make_tuple([A("b"), I(2)], X(3), 3); make_list([X(2), X(3)], X(1), 4, tail=A("bad")); b.move(I(1), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(38); make_tuple([A("a"), I(2)], X(2), 0); make_list([X(2), A("foo")], X(1), 3); b.move(I(2), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(39); make_tuple([A("a"), I(2)], X(2), 0); make_tuple([A("b")], X(3), 3); make_list([X(2), X(3)], X(1), 4); b.move(I(2), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(40); b.put_map_assoc(0, lit_empty_map, X(2), 0, [(I(1), A("a")), (I(2), A("b"))]); make_tuple([A("b"), I(1)], X(3), 3); make_list([X(2), X(3)], X(1), 4); b.move(I(2), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(41); b.make_fun3(f_ok, X(2), []); make_tuple([A("b"), I(1)], X(3), 3); make_list([X(2), X(3)], X(1), 4); b.move(I(2), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(42); make_tuple([A("a"), I(2)], X(2), 0); make_tuple([A("b")], X(3), 3); make_list([X(2), X(3)], X(1), 4); b.bif2(0, "lists", "keysort", I(2), X(1), X(0)); b.ret()
    b.label(43); b.bif2(0, "lists", "keysort", I(0), NIL(), X(0)); b.ret()
    b.label(44); make_tuple([A("a"), I(1)], X(2), 0); make_tuple([A("b"), I(2)], X(3), 3); make_tuple([A("c")], X(4), 4); make_list([X(2), X(3), X(4)], X(1), 5); b.move(I(2), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(45); make_tuple([], X(2), 0); make_tuple([A("a")], X(3), 3); make_list([X(2), X(3)], X(1), 4); b.move(I(1), X(0)); b.call_ext_only(2, "lists", "keysort")

    # cycle_case(Term, Id) (host injects cyclic Term into X(0))
    b.label(50); b.func_info("cycle_case", 2); b.label(51)
    b.select_val(X(1), 220, [(I(i), 51 + i) for i in range(1, 11)])
    b.label(52); b.is_lt(221, X(0), X(0)); b.move(A("ok"), X(0)); b.ret()
    b.label(53); b.is_ge(221, X(0), X(0)); b.move(A("ok"), X(0)); b.ret()
    b.label(54); b.move(X(0), X(1)); b.call_ext_only(2, "erlang", "<")
    b.label(55); b.move(X(0), X(1)); b.call_ext_only(2, "erlang", ">")
    b.label(56); b.move(X(0), X(1)); b.call_ext_only(2, "erlang", "=<")
    b.label(57); b.move(X(0), X(1)); b.call_ext_only(2, "erlang", ">=")
    b.label(58); b.move(X(0), X(1)); b.move(I(1), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(59); b.move(X(0), X(1)); b.move(I(1), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(60); b.move(X(0), X(1)); b.move(I(2), X(0)); b.call_ext_only(2, "lists", "keysort")
    b.label(61); b.is_lt(221, X(0), lit_empty_map); b.move(A("ok"), X(0)); b.ret()

    # heap_limit_case() under tight 3-page cap (512 words)
    b.label(70); b.func_info("heap_limit_case", 0); b.label(71)
    b.allocate(0, 0)
    b.move(I(100), X(0)); b.move(NIL(), X(1))
    b.call(2, 141)
    b.move(X(0), X(1)); b.move(I(2), X(0))
    b.call_ext(2, "lists", "keysort")
    b.deallocate(0); b.ret()

    # unknown_case(1..4) -> cap_denied
    b.label(90); b.func_info("unknown_case", 1); b.label(91)
    b.select_val(X(0), 220, [(I(1), 92), (I(2), 93), (I(3), 94), (I(4), 95)])
    b.label(92); b.move(I(1), X(0)); b.call_ext_only(1, "erlang", "make_ref")
    b.label(93); b.move(NIL(), X(0)); b.call_ext_only(1, "lists", "keysort")
    b.label(94); b.move(I(1), X(0)); b.move(NIL(), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "keysort")
    b.label(95); b.move(I(1), X(0)); b.move(I(2), X(1)); b.call_ext_only(2, "erlang", "compare")

    # Zero-alloc / tail wrappers
    b.label(110); b.func_info("tail_make_ref", 0); b.label(111); b.call_ext_only(0, "erlang", "make_ref")
    b.label(112); b.func_info("tail_keysort", 2); b.label(113); b.call_ext_only(2, "lists", "keysort")
    b.label(114); b.func_info("tail_lt", 2); b.label(115); b.call_ext_only(2, "erlang", "<")
    b.label(116); b.func_info("tail_ge", 2); b.label(117); b.call_ext_only(2, "erlang", ">=")
    b.label(118); b.func_info("tail_le", 2); b.label(119); b.call_ext_only(2, "erlang", "=<")
    b.label(120); b.func_info("tail_gt", 2); b.label(121); b.call_ext_only(2, "erlang", ">")

    # Helper fun () -> ok
    b.label(130); b.func_info("-main/0-fun-0-", 0); b.label(131)
    b.move(A("ok"), X(0))
    b.ret()

    # make_tuple_list(N, Acc) -> [{1, N}, ..., {N, 1} | Acc]
    b.label(140); b.func_info("make_tuple_list", 2); b.label(141)
    b.is_eq_exact(142, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(142)
    b.allocate(2, 2)
    b.move(X(0), Y(0))
    b.move(X(1), Y(1))
    b.gc_bif2(0, 0, "erlang", "-", I(101), Y(0), X(2))
    b.test_heap(5, 3)
    b.put_tuple2(X(3), [Y(0), X(2)])
    b.put_list(X(3), Y(1), X(1))
    b.gc_bif2(0, 2, "erlang", "-", Y(0), I(1), X(0))
    b.call_last(2, 141, 2)

    # Zero-alloc z=4 literal guard comparison checks
    b.label(150); b.func_info("is_lt_lit_check", 1); b.label(151)
    b.is_lt(152, X(0), lit_map_ac)
    b.move(A("true"), X(0))
    b.ret()
    b.label(152)
    b.move(A("false"), X(0))
    b.ret()

    b.label(156); b.func_info("is_ge_lit_check", 1); b.label(157)
    b.is_ge(158, X(0), lit_tup_12)
    b.move(A("true"), X(0))
    b.ret()
    b.label(158)
    b.move(A("false"), X(0))
    b.ret()

    # Non-key cyclic payload ignored by keysort(1, [{2, C}, {1, ok}])
    b.label(162); b.func_info("nonkey_cycle_ok", 1); b.label(163)
    b.allocate(0, 1)
    b.move(X(0), X(1))
    b.move(I(1), X(0))
    b.call_ext(2, "lists", "keysort")
    b.get_list(X(0), X(1), X(2))
    b.get_tuple_element(X(1), 0, X(3))
    assert_eq(X(3), I(1))
    b.get_list(X(2), X(4), X(5))
    assert_eq(X(5), NIL())
    b.get_tuple_element(X(4), 0, X(6))
    assert_eq(X(6), I(2))
    b.move(A("ok"), X(0))
    b.deallocate(0)
    b.ret()

    # Assert traps
    b.label(220)
    b.badmatch(X(0))
    b.label(221)
    b.move(A("swallowed_cycle"), X(0))
    b.ret()

    b.int_code_end()
    return b.build()


def build_w21_key_mon() -> bytes:
    """Wave 21: lists:{keydelete/3, keytake/3, ukeysort/2} and erlang:demonitor/1,2."""
    b = BeamBuilder("w21_key_mon")
    A = b.A
    for fn, arity, lbl in [
        ("main", 0, 2),
        ("worker_wait", 0, 11),
        ("worker_steal_demon", 2, 21),
        ("grow_main", 0, 41),
        ("make_tuple_list", 2, 51),
        ("make_dup_list", 3, 61),
        ("ukeysort_dedup_tight", 0, 71),
        ("badarg_case", 1, 81),
        ("cycle_case", 2, 101),
        ("heap_limit_case", 0, 111),
        ("unknown_case", 1, 121),
        ("tail_keydelete", 3, 131),
        ("tail_keytake", 3, 133),
        ("tail_ukeysort", 2, 135),
        ("tail_demonitor1", 1, 137),
        ("tail_demonitor2", 2, 139),
        ("bif1_demonitor", 1, 141),
        ("bif2_demonitor", 2, 143),
        ("nonkey_cycle_ukeysort", 1, 145),
    ]:
        b.export(fn, arity, lbl)

    f_dummy = b.fun_entry("-main/0-fun-0-", 0, 151, 0, old_uniq=2101)

    lit_empty_map = b.lit({})
    lit_map_k1 = b.lit({AtomRef("k"): 1})
    lit_opts_flush = b.lit([AtomRef("flush")])
    lit_opts_info = b.lit([AtomRef("info")])
    lit_opts_fi = b.lit([AtomRef("flush"), AtomRef("info")])
    lit_opts_dup = b.lit([AtomRef("flush"), AtomRef("flush"), AtomRef("info"), AtomRef("info")])
    lit_boxed_key = b.lit((AtomRef("k"), 42))
    lit_tup_a = b.lit((AtomRef("a"),))
    lit_tup_7a = b.lit((7, AtomRef("a")))
    lit_tup_7b = b.lit((7, AtomRef("b")))
    lit_mod = b.lit(AtomRef("w21_key_mon"))
    lit_w_wait = b.lit(AtomRef("worker_wait"))
    lit_w_steal = b.lit(AtomRef("worker_steal_demon"))

    def make_list(elems: List[Op], dst: Op, live: int, tail: Op | None = None) -> None:
        if tail is None:
            b.move(NIL(), dst)
        else:
            b.move(tail, dst)
        if not elems:
            return
        b.test_heap(2 * len(elems), live)
        for e in reversed(elems):
            b.put_list(e, dst, dst)

    def make_tuple(elems: List[Op], dst: Op, live: int) -> None:
        b.test_heap(len(elems) + 1, live)
        b.put_tuple2(dst, elems)

    def assert_eq(got: Op, exp: Op) -> None:
        b.is_eq_exact(220, got, exp)

    def assert_mailbox_empty(wait_lbl: int) -> None:
        # receive _ -> badmatch after 0 -> ok end
        b.loop_rec(wait_lbl, X(0))
        b.remove_message()
        b.jump(220)
        b.label(wait_lbl)
        b.timeout()

    def recv_down_for(ref_reg: Op, loop_lbl: int, next_lbl: int, wait_lbl: int) -> None:
        b.label(loop_lbl)
        b.loop_rec(wait_lbl, X(0))
        b.is_tuple(next_lbl, X(0))
        b.test_arity(next_lbl, X(0), 5)
        b.get_tuple_element(X(0), 0, X(1))
        b.is_eq_exact(next_lbl, X(1), A("DOWN"))
        b.get_tuple_element(X(0), 1, X(1))
        b.is_eq_exact(next_lbl, X(1), ref_reg)
        b.remove_message()
        b.jump(wait_lbl + 1)
        b.label(next_lbl)
        b.loop_rec_end(loop_lbl)
        b.label(wait_lbl)
        b.wait(loop_lbl)
        b.label(wait_lbl + 1)

    def assert_tuple_elems(tup: Op, expected: List[Op], tmp: Op) -> None:
        b.is_tuple(220, tup)
        b.test_arity(220, tup, len(expected))
        for idx, exp in enumerate(expected):
            b.get_tuple_element(tup, idx, tmp)
            assert_eq(tmp, exp)

    # ------------------------------------------------------------------
    # main/0 -> {ok, 2121}
    # ------------------------------------------------------------------
    b.label(1); b.func_info("main", 0); b.label(2)
    b.allocate(8, 0)
    b.init_yregs([Y(0), Y(1), Y(2), Y(3), Y(4), Y(5), Y(6), Y(7)])

    # --- A. lists:keydelete/3 ---
    # Build kd_miss -> Y(6), kd_list -> Y(7) on process heap
    make_tuple([A("x")], X(0), 0)
    make_tuple([A("y"), I(1)], X(1), 1)
    make_list([A("skip"), X(0), X(1)], Y(6), 2)

    make_tuple([A("only_one")], X(0), 0)
    make_tuple([A("a"), I(1)], X(1), 1)
    make_tuple([A("b"), I(2)], X(2), 2)
    make_tuple([A("a"), I(3)], X(3), 3)
    make_tuple([A("c"), I(4)], X(4), 4)
    make_list([A("skip"), X(0), lit_map_k1, X(1), X(2), X(3), X(4)], Y(7), 5)

    # 1. empty list -> []
    b.move(A("a"), X(0))
    b.move(I(1), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "lists", "keydelete")
    assert_eq(X(0), NIL())

    # 2. miss (skips atom, short tuple) -> unchanged list
    b.move(A("missing"), X(0))
    b.move(I(1), X(1))
    b.move(Y(6), X(2))
    b.call_ext(3, "lists", "keydelete")
    assert_eq(X(0), Y(6))

    # 3. hit at middle with non-tuples/short-tuple/map skipped + duplicate keys (only FIRST removed)
    b.move(A("a"), X(0))
    b.move(I(1), X(1))
    b.move(Y(7), X(2))
    b.call_ext(3, "lists", "keydelete")
    # Expect: [skip, {only_one}, #{k=>1}, {b, 2}, {a, 3}, {c, 4}]
    b.get_list(X(0), X(1), X(0)); assert_eq(X(1), A("skip"))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("only_one")], X(2))
    b.get_list(X(0), X(1), X(0)); b.is_map(220, X(1))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("b"), I(2)], X(2))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("a"), I(3)], X(2))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("c"), I(4)], X(2))
    assert_eq(X(0), NIL())

    # 4. hit at head (skipping first tuple deleted)
    make_tuple([A("a"), I(1)], X(3), 4)
    make_tuple([A("b"), I(2)], X(4), 5)
    make_list([X(3), X(4)], Y(0), 5)
    b.move(A("a"), X(0))
    b.move(I(1), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "lists", "keydelete")
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("b"), I(2)], X(2))
    assert_eq(X(0), NIL())

    # 5. hit at last & keypos=2
    b.move(I(2), X(0))
    b.move(I(2), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "lists", "keydelete")
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("a"), I(1)], X(2))
    assert_eq(X(0), NIL())

    # 6. immutability of Y(0)
    b.get_list(Y(0), X(1), X(2)); assert_tuple_elems(X(1), [A("a"), I(1)], X(3))
    b.get_list(X(2), X(1), X(2)); assert_tuple_elems(X(1), [A("b"), I(2)], X(3))
    assert_eq(X(2), NIL())

    # 7. skipping fun closure in keydelete
    b.make_fun3(f_dummy, X(3), [])
    make_tuple([A("hit"), I(9)], X(4), 5)
    make_list([X(3), lit_empty_map, X(4)], X(2), 5)
    b.move(A("hit"), X(0))
    b.move(I(1), X(1))
    b.call_ext(3, "lists", "keydelete")
    b.get_list(X(0), X(1), X(0)); b.is_function(220, X(1))
    b.get_list(X(0), X(1), X(0)); b.is_map(220, X(1))
    assert_eq(X(0), NIL())

    # 8. boxed key equality at pos 2
    make_tuple([A("k"), I(99)], X(3), 0)
    make_tuple([I(1), lit_boxed_key], X(4), 4)
    make_tuple([I(2), X(3)], X(5), 5)
    make_tuple([I(3), lit_boxed_key], X(6), 6)
    make_list([X(4), X(5), X(6)], Y(5), 7)

    b.move(lit_boxed_key, X(0))
    b.move(I(2), X(1))
    b.move(Y(5), X(2))
    b.call_ext(3, "lists", "keydelete")
    b.get_list(X(0), X(1), X(0))
    b.get_tuple_element(X(1), 0, X(2)); assert_eq(X(2), I(2))
    b.get_tuple_element(X(1), 1, X(2)); assert_tuple_elems(X(2), [A("k"), I(99)], X(3))
    b.get_list(X(0), X(1), X(0)); b.get_tuple_element(X(1), 0, X(2)); assert_eq(X(2), I(3))
    assert_eq(X(0), NIL())

    # --- B. lists:keytake/3 ---
    # 1. empty list -> false
    b.move(A("a"), X(0))
    b.move(I(1), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "lists", "keytake")
    assert_eq(X(0), A("false"))

    # 2. miss -> false
    b.move(A("nope"), X(0))
    b.move(I(1), X(1))
    b.move(Y(6), X(2))
    b.call_ext(3, "lists", "keytake")
    assert_eq(X(0), A("false"))

    # 3. hit at middle (first duplicate extracted, skips non-tuples/short/map)
    b.move(A("a"), X(0))
    b.move(I(1), X(1))
    b.move(Y(7), X(2))
    b.call_ext(3, "lists", "keytake")
    b.is_tuple(220, X(0))
    b.test_arity(220, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1)); assert_eq(X(1), A("value"))
    b.get_tuple_element(X(0), 1, X(1)); assert_tuple_elems(X(1), [A("a"), I(1)], X(2))
    b.get_tuple_element(X(0), 2, X(0))
    b.get_list(X(0), X(1), X(0)); assert_eq(X(1), A("skip"))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("only_one")], X(2))
    b.get_list(X(0), X(1), X(0)); b.is_map(220, X(1))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("b"), I(2)], X(2))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("a"), I(3)], X(2))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("c"), I(4)], X(2))
    assert_eq(X(0), NIL())

    # 4. hit at head
    b.move(A("a"), X(0))
    b.move(I(1), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "lists", "keytake")
    b.is_tuple(220, X(0)); b.test_arity(220, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1)); assert_eq(X(1), A("value"))
    b.get_tuple_element(X(0), 1, X(1)); assert_tuple_elems(X(1), [A("a"), I(1)], X(2))
    b.get_tuple_element(X(0), 2, X(0))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("b"), I(2)], X(2))
    assert_eq(X(0), NIL())

    # 5. hit at last & pos=2
    b.move(I(2), X(0))
    b.move(I(2), X(1))
    b.move(Y(0), X(2))
    b.call_ext(3, "lists", "keytake")
    b.is_tuple(220, X(0)); b.test_arity(220, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1)); assert_eq(X(1), A("value"))
    b.get_tuple_element(X(0), 1, X(1)); assert_tuple_elems(X(1), [A("b"), I(2)], X(2))
    b.get_tuple_element(X(0), 2, X(0))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("a"), I(1)], X(2))
    assert_eq(X(0), NIL())

    # 6. boxed key match at pos 2
    b.move(lit_boxed_key, X(0))
    b.move(I(2), X(1))
    b.move(Y(5), X(2))
    b.call_ext(3, "lists", "keytake")
    b.is_tuple(220, X(0)); b.test_arity(220, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1)); assert_eq(X(1), A("value"))
    b.get_tuple_element(X(0), 1, X(1)); b.get_tuple_element(X(1), 0, X(2)); assert_eq(X(2), I(1))

    # --- C. lists:ukeysort/2 ---
    # 1. empty list -> []
    b.move(I(1), X(0))
    b.move(NIL(), X(1))
    b.call_ext(2, "lists", "ukeysort")
    assert_eq(X(0), NIL())

    # 2. singleton non-tuple and short tuple (OTP clause)
    make_list([A("foo")], X(1), 2)
    b.move(I(5), X(0))
    b.call_ext(2, "lists", "ukeysort")
    b.get_list(X(0), X(1), X(2)); assert_eq(X(1), A("foo")); assert_eq(X(2), NIL())

    make_list([lit_tup_a], X(1), 2)
    b.move(I(2), X(0))
    b.call_ext(2, "lists", "ukeysort")
    b.get_list(X(0), X(1), X(2)); assert_tuple_elems(X(1), [A("a")], X(3)); assert_eq(X(2), NIL())

    # 3. sort + stable dedup (first occurrence retained!)
    make_tuple([I(2), A("first2")], X(2), 0)
    make_tuple([I(1), A("first1")], X(3), 3)
    make_tuple([I(2), A("second2")], X(4), 4)
    make_tuple([I(1), A("second1")], X(5), 5)
    make_tuple([I(3), A("only3")], X(6), 6)
    make_list([X(2), X(3), X(4), X(5), X(6)], Y(5), 7)

    b.move(I(1), X(0))
    b.move(Y(5), X(1))
    b.call_ext(2, "lists", "ukeysort")
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [I(1), A("first1")], X(2))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [I(2), A("first2")], X(2))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [I(3), A("only3")], X(2))
    assert_eq(X(0), NIL())

    # 4. mixed arities
    make_tuple([I(2), A("a"), A("extra")], X(2), 0)
    make_tuple([I(1), A("b")], X(3), 3)
    make_tuple([I(2), A("c")], X(4), 4)
    make_list([X(2), X(3), X(4)], X(1), 5)
    b.move(I(1), X(0))
    b.call_ext(2, "lists", "ukeysort")
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [I(1), A("b")], X(2))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [I(2), A("a"), A("extra")], X(2))
    assert_eq(X(0), NIL())

    # 5. keypos=2
    make_tuple([A("x"), A("b")], X(2), 0)
    make_tuple([A("y"), A("a")], X(3), 3)
    make_tuple([A("z"), A("b")], X(4), 4)
    make_list([X(2), X(3), X(4)], X(1), 5)
    b.move(I(2), X(0))
    b.call_ext(2, "lists", "ukeysort")
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("y"), A("a")], X(2))
    b.get_list(X(0), X(1), X(0)); assert_tuple_elems(X(1), [A("x"), A("b")], X(2))
    assert_eq(X(0), NIL())

    # 6. full OTP term key order + dedup
    make_tuple([b.lit(b"\x00"), I(7)], X(2), 0)
    make_list([I(1)], X(10), 3)
    make_tuple([X(10), I(6)], X(3), 11)
    make_tuple([NIL(), I(5)], X(4), 4)
    make_tuple([lit_map_k1, I(4)], X(5), 5)
    make_tuple([I(1), I(2)], X(10), 6)
    make_tuple([X(10), I(3)], X(6), 11)
    make_tuple([A("a"), I(2)], X(7), 7)
    make_tuple([I(9), I(1)], X(8), 8)
    make_tuple([A("a"), I(99)], X(9), 9)
    make_list([X(2), X(3), X(4), X(5), X(6), X(7), X(8), X(9)], X(1), 10)
    b.move(I(1), X(0))
    b.call_ext(2, "lists", "ukeysort")
    for exp_idx in [1, 2, 3, 4, 5, 6, 7]:
        b.get_list(X(0), X(1), X(0))
        b.get_tuple_element(X(1), 1, X(2))
        assert_eq(X(2), I(exp_idx))
    assert_eq(X(0), NIL())

    # 7. immutability of Y(5) (uk_list, still 5 items)
    b.bif1(220, "erlang", "length", Y(5), X(0))
    assert_eq(X(0), I(5))

    # --- D. erlang:demonitor/1,2 ---
    # 1. demonitor(Ref) on live worker -> true, worker exits, no DOWN
    b.move(lit_mod, X(0)); b.move(lit_w_wait, X(1)); b.move(NIL(), X(2))
    b.call_ext(3, "erlang", "spawn")
    b.move(X(0), Y(1))  # W1

    b.move(A("process"), X(0)); b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(2))  # R1

    b.move(A("process"), X(0)); b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(3))  # R1b

    b.move(Y(2), X(0))
    b.call_ext(1, "erlang", "demonitor")
    assert_eq(X(0), A("true"))

    # Also verify demonitor(R1, [info]) now returns false
    b.move(Y(2), X(0)); b.move(lit_opts_info, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("false"))

    # Stop W1, receive DOWN for R1b, verify NO DOWN for R1
    b.move(Y(1), X(0)); b.move(A("stop"), X(1)); b.send()
    recv_down_for(Y(3), 160, 161, 162)
    assert_mailbox_empty(164)

    # 2. demonitor on dead pid: [info] -> false (keeps DOWN), [flush, info] -> false (flushes), [flush] -> true
    b.move(A("process"), X(0)); b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(2))  # Rd

    b.move(Y(2), X(0)); b.move(lit_opts_info, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("false"))

    b.move(Y(2), X(0)); b.move(lit_opts_fi, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("false"))

    b.move(Y(2), X(0)); b.move(lit_opts_flush, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("true"))
    assert_mailbox_empty(165)

    # 3. demonitor with [], [info], [flush, info], duplicate opts on active monitors
    b.move(lit_mod, X(0)); b.move(lit_w_wait, X(1)); b.move(NIL(), X(2))
    b.call_ext(3, "erlang", "spawn")
    b.move(X(0), Y(1))  # W2

    b.move(A("process"), X(0)); b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(2))  # Ra
    b.move(Y(2), X(0)); b.move(NIL(), X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("true"))

    b.move(A("process"), X(0)); b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(2))  # Rb
    b.move(Y(2), X(0)); b.move(lit_opts_info, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("true"))

    b.move(A("process"), X(0)); b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(2))  # Rc
    b.move(Y(2), X(0)); b.move(lit_opts_dup, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("true"))

    # Duplicate opts on already-demonitored ref -> false
    b.move(Y(2), X(0)); b.move(lit_opts_dup, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("false"))

    # 4. Ownership isolation: helper cannot demonitor parent's monitor
    b.move(A("process"), X(0)); b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(4))  # R_own

    b.bif0("erlang", "self", X(3))
    make_list([X(3), Y(4)], X(2), 4)
    b.move(lit_mod, X(0)); b.move(lit_w_steal, X(1))
    b.call_ext(3, "erlang", "spawn")

    # Wait for {steal_res, false}
    b.label(166)
    b.loop_rec(168, X(0))
    b.is_tuple(167, X(0))
    b.test_arity(167, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1)); b.is_eq_exact(167, X(1), A("steal_res"))
    b.get_tuple_element(X(0), 1, X(1)); assert_eq(X(1), A("false"))
    b.remove_message()
    b.jump(169)
    b.label(167)
    b.loop_rec_end(166)
    b.label(168)
    b.wait(166)
    b.label(169)

    # 5. Flush DOWN sandwiched between {keep, 1} and {keep, 2}
    # First enqueue {keep, 1}
    b.bif0("erlang", "self", X(0))
    make_tuple([A("keep"), I(1)], X(1), 2)
    b.send()

    # Monitor W2 with R_flush (in addition to R_own)
    b.move(A("process"), X(0)); b.move(Y(1), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(5))  # R_flush

    # Stop W2, wait for R_own DOWN (guarantees R_flush DOWN is in mailbox too)
    b.move(Y(1), X(0)); b.move(A("stop"), X(1)); b.send()
    recv_down_for(Y(4), 170, 171, 172)

    # Enqueue {keep, 2}
    b.bif0("erlang", "self", X(0))
    make_tuple([A("keep"), I(2)], X(1), 2)
    b.send()

    # Flush R_flush -> false
    b.move(Y(5), X(0)); b.move(lit_opts_fi, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("false"))

    # Verify {keep, 1} then {keep, 2}, then empty mailbox
    b.label(174)
    b.loop_rec(175, X(0))
    assert_tuple_elems(X(0), [A("keep"), I(1)], X(1))
    b.remove_message()
    b.jump(176)
    b.label(175)
    b.wait(174)
    b.label(176)

    b.label(177)
    b.loop_rec(178, X(0))
    assert_tuple_elems(X(0), [A("keep"), I(2)], X(1))
    b.remove_message()
    b.jump(179)
    b.label(178)
    b.wait(177)
    b.label(179)
    assert_mailbox_empty(180)

    # 6. Unknown ref from make_ref/0
    b.bif0("erlang", "make_ref", Y(6))
    b.move(Y(6), X(0)); b.move(lit_opts_info, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("false"))
    b.move(Y(6), X(0)); b.move(lit_opts_flush, X(1))
    b.call_ext(2, "erlang", "demonitor")
    assert_eq(X(0), A("true"))

    make_tuple([A("ok"), I(2121)], X(0), 0)
    b.deallocate(8)
    b.ret()

    # ------------------------------------------------------------------
    # worker_wait/0
    # ------------------------------------------------------------------
    b.label(10); b.func_info("worker_wait", 0); b.label(11)
    b.label(12)
    b.loop_rec(14, X(0))
    b.is_eq_exact(13, X(0), A("stop"))
    b.remove_message()
    b.move(A("ok"), X(0))
    b.ret()
    b.label(13)
    b.loop_rec_end(12)
    b.label(14)
    b.wait(12)

    # ------------------------------------------------------------------
    # worker_steal_demon/2 -> sends {steal_res, Res} to Caller
    # ------------------------------------------------------------------
    b.label(20); b.func_info("worker_steal_demon", 2); b.label(21)
    b.allocate(1, 2)
    b.move(X(0), Y(0))
    b.move(X(1), X(0))
    b.move(lit_opts_info, X(1))
    b.call_ext(2, "erlang", "demonitor")
    make_tuple([A("steal_res"), X(0)], X(1), 1)
    b.move(Y(0), X(0))
    b.send()
    b.move(A("ok"), X(0))
    b.deallocate(1)
    b.ret()

    # ------------------------------------------------------------------
    # grow_main/0 -> forces GC + 3p->4p arena growth across keydelete/keytake/ukeysort
    # ------------------------------------------------------------------
    b.label(40); b.func_info("grow_main", 0); b.label(41)
    b.allocate(2, 0)
    b.init_yregs([Y(0), Y(1)])
    b.move(I(120), X(0))
    b.move(NIL(), X(1))
    b.call(2, 51)  # [{120, 120}, ..., {1, 1}] (len 120)
    b.move(X(0), Y(0))

    b.move(I(1), X(0))
    b.move(Y(0), X(1))
    b.call_ext(2, "lists", "ukeysort")
    b.move(X(0), Y(1))

    # keydelete last element (120)
    b.move(I(120), X(0))
    b.move(I(1), X(1))
    b.move(Y(1), X(2))
    b.call_ext(3, "lists", "keydelete")
    b.bif1(220, "erlang", "length", X(0), X(1))
    assert_eq(X(1), I(119))

    # keytake element 60
    b.move(I(60), X(0))
    b.move(I(1), X(1))
    b.move(Y(1), X(2))
    b.call_ext(3, "lists", "keytake")
    b.is_tuple(220, X(0)); b.test_arity(220, X(0), 3)
    b.get_tuple_element(X(0), 1, X(1))
    assert_tuple_elems(X(1), [I(60), I(60)], X(2))
    b.get_tuple_element(X(0), 2, X(0))
    b.bif1(220, "erlang", "length", X(0), X(1))
    assert_eq(X(1), I(119))

    make_tuple([A("ok"), I(2199)], X(0), 0)
    b.deallocate(2)
    b.ret()

    # make_tuple_list(N, Acc) -> [{N, N}, ..., {1, 1} | Acc]
    b.label(50); b.func_info("make_tuple_list", 2); b.label(51)
    b.is_eq_exact(52, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(52)
    b.test_heap(5, 2)
    b.put_tuple2(X(2), [X(0), X(0)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(220, 2, "erlang", "-", X(0), I(1), X(0))
    b.call_only(2, 51)

    # make_dup_list(N, T, Acc) -> N copies of T prepended to Acc
    b.label(60); b.func_info("make_dup_list", 3); b.label(61)
    b.is_eq_exact(62, X(0), I(0))
    b.move(X(2), X(0))
    b.ret()
    b.label(62)
    b.test_heap(2, 3)
    b.put_list(X(1), X(2), X(2))
    b.gc_bif2(220, 3, "erlang", "-", X(0), I(1), X(0))
    b.call_only(3, 61)

    # ukeysort_dedup_tight/0 -> 140 alternating shared tuples {7,a}/{7,b} -> [{7,a}] under 3p cap
    b.label(70); b.func_info("ukeysort_dedup_tight", 0); b.label(71)
    b.allocate(1, 0)
    b.move(I(70), X(0))
    b.move(lit_tup_7b, X(1))
    b.move(NIL(), X(2))
    b.call(3, 61)
    b.move(X(0), X(2))
    b.move(I(70), X(0))
    b.move(lit_tup_7a, X(1))
    b.call(3, 61)
    b.move(X(0), X(1))
    b.move(I(1), X(0))
    b.call_ext(2, "lists", "ukeysort")
    b.get_list(X(0), X(1), X(2))
    assert_eq(X(2), NIL())
    assert_tuple_elems(X(1), [I(7), A("a")], X(3))
    make_tuple([A("ok"), I(7)], X(0), 0)
    b.deallocate(1)
    b.ret()

    # badarg_case(Tag)
    b.label(80); b.func_info("badarg_case", 1); b.label(81)
    b.select_val(X(0), 220, [
        (I(0), 82), (I(1), 83), (I(2), 84), (I(3), 85), (I(4), 86),
        (I(5), 87), (I(6), 88), (I(7), 89), (I(8), 90), (I(9), 91),
        (I(10), 92), (I(11), 93), (I(12), 94), (I(13), 95), (I(14), 96),
        (I(15), 97), (I(16), 98), (I(17), 99),
    ])

    # keydelete badargs
    b.label(82)  # N=0 on []
    b.move(A("a"), X(0)); b.move(I(0), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "keydelete")
    b.label(83)  # N=-1 on []
    b.move(A("a"), X(0)); b.move(I(-1), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "keydelete")
    b.label(84)  # N=foo
    b.move(A("a"), X(0)); b.move(A("foo"), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "keydelete")
    b.label(85)  # non-list
    b.move(A("a"), X(0)); b.move(I(1), X(1)); b.move(A("notlist"), X(2)); b.call_ext_only(3, "lists", "keydelete")
    b.label(86)  # improper tail before match
    make_tuple([A("b"), I(1)], X(3), 4)
    make_list([X(3)], X(2), 4, tail=A("bad"))
    b.move(A("a"), X(0)); b.move(I(1), X(1)); b.call_ext_only(3, "lists", "keydelete")
    b.label(87)  # improper tail after match
    make_tuple([A("a"), I(1)], X(3), 4)
    make_list([X(3)], X(2), 4, tail=A("bad"))
    b.move(A("a"), X(0)); b.move(I(1), X(1)); b.call_ext_only(3, "lists", "keydelete")

    # keytake badargs
    b.label(88)  # N=0 on []
    b.move(A("a"), X(0)); b.move(I(0), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "lists", "keytake")
    b.label(89)  # non-list
    b.move(A("a"), X(0)); b.move(I(1), X(1)); b.move(I(9), X(2)); b.call_ext_only(3, "lists", "keytake")
    b.label(90)  # improper tail after match
    make_tuple([A("a"), I(1)], X(3), 4)
    make_list([X(3)], X(2), 4, tail=A("bad"))
    b.move(A("a"), X(0)); b.move(I(1), X(1)); b.call_ext_only(3, "lists", "keytake")

    # ukeysort badargs
    b.label(91)  # N=0 on []
    b.move(I(0), X(0)); b.move(NIL(), X(1)); b.call_ext_only(2, "lists", "ukeysort")
    b.label(92)  # non-tuple in len>=2
    make_list([lit_tup_a, A("foo")], X(1), 2)
    b.move(I(1), X(0)); b.call_ext_only(2, "lists", "ukeysort")
    b.label(93)  # map in len>=2
    make_list([lit_tup_a, lit_empty_map], X(1), 2)
    b.move(I(1), X(0)); b.call_ext_only(2, "lists", "ukeysort")
    b.label(94)  # short tuple in len>=2
    make_list([lit_tup_a, lit_tup_a], X(1), 2)
    b.move(I(2), X(0)); b.call_ext_only(2, "lists", "ukeysort")
    b.label(95)  # improper list
    make_list([lit_tup_a], X(1), 2, tail=A("bad"))
    b.move(I(1), X(0)); b.call_ext_only(2, "lists", "ukeysort")

    # demonitor badargs
    b.label(96)  # demonitor(int)
    b.move(I(42), X(0)); b.call_ext_only(1, "erlang", "demonitor")
    b.label(97)  # demonitor(ref, [badopt])
    b.bif0("erlang", "make_ref", X(0))
    make_list([A("bogus")], X(1), 1)
    b.call_ext_only(2, "erlang", "demonitor")
    b.label(98)  # demonitor(ref, notlist)
    b.bif0("erlang", "make_ref", X(0))
    b.move(A("flush"), X(1))
    b.call_ext_only(2, "erlang", "demonitor")
    b.label(99)  # demonitor(ref, [flush | bad])
    b.bif0("erlang", "make_ref", X(0))
    make_list([A("flush")], X(1), 1, tail=A("bad"))
    b.call_ext_only(2, "erlang", "demonitor")

    # cycle_case(Tag, CyclicTerm)
    b.label(100); b.func_info("cycle_case", 2); b.label(101)
    b.select_val(X(0), 220, [
        (I(0), 102), (I(1), 103), (I(2), 104), (I(3), 105), (I(4), 106),
    ])
    b.label(102)  # keydelete cyclic
    b.move(X(1), X(2)); b.move(A("a"), X(0)); b.move(I(1), X(1)); b.call_ext_only(3, "lists", "keydelete")
    b.label(103)  # keytake cyclic
    b.move(X(1), X(2)); b.move(A("a"), X(0)); b.move(I(1), X(1)); b.call_ext_only(3, "lists", "keytake")
    b.label(104)  # ukeysort cyclic outer list
    b.move(I(1), X(0)); b.call_ext_only(2, "lists", "ukeysort")
    b.label(105)  # ukeysort cyclic key
    b.move(I(1), X(0)); b.call_ext_only(2, "lists", "ukeysort")
    b.label(106)  # demonitor cyclic opts
    b.bif0("erlang", "make_ref", X(0)); b.call_ext_only(2, "erlang", "demonitor")

    # heap_limit_case/0 -> 90 unique tuples ukeysort under tight 3p cap
    b.label(110); b.func_info("heap_limit_case", 0); b.label(111)
    b.allocate(0, 0)
    b.move(I(90), X(0))
    b.move(NIL(), X(1))
    b.call(2, 51)
    b.move(X(0), X(1))
    b.move(I(1), X(0))
    b.call_ext(2, "lists", "ukeysort")
    b.deallocate(0)
    b.ret()

    # unknown_case(Tag) -> cap_denied
    b.label(120); b.func_info("unknown_case", 1); b.label(121)
    b.select_val(X(0), 220, [
        (I(0), 122), (I(1), 123), (I(2), 124), (I(3), 125),
    ])
    b.label(122)
    b.move(A("a"), X(0)); b.move(I(1), X(1)); b.call_ext_only(2, "lists", "keydelete")
    b.label(123)
    b.move(A("a"), X(0)); b.move(I(1), X(1)); b.call_ext_only(2, "lists", "keytake")
    b.label(124)
    b.move(NIL(), X(0)); b.call_ext_only(1, "lists", "ukeysort")
    b.label(125)
    b.move(I(1), X(0)); b.move(NIL(), X(1)); b.move(NIL(), X(2)); b.call_ext_only(3, "erlang", "demonitor")

    # Tail / bif helpers
    b.label(130); b.func_info("tail_keydelete", 3); b.label(131)
    b.call_ext_only(3, "lists", "keydelete")
    b.label(132); b.func_info("tail_keytake", 3); b.label(133)
    b.call_ext_only(3, "lists", "keytake")
    b.label(134); b.func_info("tail_ukeysort", 2); b.label(135)
    b.call_ext_only(2, "lists", "ukeysort")
    b.label(136); b.func_info("tail_demonitor1", 1); b.label(137)
    b.call_ext_only(1, "erlang", "demonitor")
    b.label(138); b.func_info("tail_demonitor2", 2); b.label(139)
    b.call_ext_only(2, "erlang", "demonitor")
    b.label(140); b.func_info("bif1_demonitor", 1); b.label(141)
    b.bif1(221, "erlang", "demonitor", X(0), X(0))
    b.ret()
    b.label(142); b.func_info("bif2_demonitor", 2); b.label(143)
    b.bif2(221, "erlang", "demonitor", X(0), X(1), X(0))
    b.ret()

    # Non-key cyclic payload ignored by ukeysort(1, [{2, C}, {1, ok}, {2, C2}])
    b.label(144); b.func_info("nonkey_cycle_ukeysort", 1); b.label(145)
    b.allocate(0, 1)
    b.move(X(0), X(1))
    b.move(I(1), X(0))
    b.call_ext(2, "lists", "ukeysort")
    b.get_list(X(0), X(1), X(2))
    b.get_tuple_element(X(1), 0, X(3)); assert_eq(X(3), I(1))
    b.get_list(X(2), X(4), X(5)); assert_eq(X(5), NIL())
    b.get_tuple_element(X(4), 0, X(6)); assert_eq(X(6), I(2))
    b.move(A("ok"), X(0))
    b.deallocate(0)
    b.ret()

    # f_dummy/0
    b.label(150); b.func_info("-main/0-fun-0-", 0); b.label(151)
    b.move(A("ok"), X(0))
    b.ret()

    # Assert traps
    b.label(220)
    b.badmatch(X(0))
    b.label(221)
    b.move(A("swallowed"), X(0))
    b.ret()

    b.int_code_end()
    return b.build()


def build_w22_vfs_actors() -> bytes:
    """Wave 22: capability-scoped rbt_vfs BIFs + real multi-process actor fixture.

    main/0:
      - Reads hello.txt and config.txt from Packages/1 via rbt_cap:pkg_open_bin/1,
        pkg_read/3, pkg_close/1.
      - Spawns two monitored worker processes (worker_hello/0, worker_cfg/0),
        passes asset data via message passing, selectively receives both
        worker replies, and demonitors both refs with [flush].
      - Creates dir "beam_out" via rbt_vfs:mkdir/2.
      - Verifies traversal escape "../escape" returns {error, eperm} on open & stat.
      - Verifies missing file returns {error, enoent}.
      - Writes iodata [Part1, Part2] (43 bytes) to "beam_out/report.tmp" via open/3+write/2.
      - Closes handle, verifies stale read/close return {error, ebadf}.
      - Lists "beam_out" and verifies entry {<<"report.tmp">>, file, 43}.
      - Renames "beam_out/report.tmp" -> "beam_out/report.txt" and stats both paths.
      - Opens "beam_out/report.txt", reads full 43 bytes, truncates to 21 bytes
        via rbt_vfs:truncate/3, closes, re-opens read-only, reads 21 bytes,
        verifies EOF (<<>>), closes, verifies stat size == 21.
      - Logs "beam w22 ok\n" via rbt_cap:log/1 and returns {ok, 2222}.
    """
    b = BeamBuilder("w22_vfs_actors")
    A = b.A

    for fn, arity, lbl in [
        ("main", 0, 2),
        ("worker_hello", 0, 11),
        ("worker_cfg", 0, 21),
        ("neg_eperm", 0, 31),
        ("neg_enoent", 0, 41),
        ("neg_enomem", 0, 51),
        ("neg_ebadf", 0, 61),
        ("neg_revoke", 0, 71),
        ("neg_unknown", 0, 81),
        ("test_unlink", 0, 91),
        ("test_child_cap", 0, 101),
    ]:
        b.export(fn, arity, lbl)

    lit_hello_hash = b.lit(PAL_TEST_HELLO_SHA256_PREFIX)
    lit_config_hash = b.lit(PAL_TEST_CONFIG_SHA256_PREFIX)
    lit_hello_bytes = b.lit(PAL_TEST_HELLO_BYTES)
    lit_cfg_bytes = b.lit(PAL_TEST_CONFIG_BYTES)
    part1_bytes = b"HELLO=" + PAL_TEST_HELLO_BYTES + b";"
    part2_bytes = b"CFG=" + PAL_TEST_CONFIG_BYTES
    full_bytes = part1_bytes + part2_bytes
    trunc_bytes = b"HELLO=" + PAL_TEST_HELLO_BYTES
    lit_part1 = b.lit(part1_bytes)
    lit_part2 = b.lit(part2_bytes)
    lit_full = b.lit(full_bytes)
    lit_trunc = b.lit(trunc_bytes)
    lit_dir = b.lit(b"beam_out")
    lit_tmp = b.lit(b"beam_out/report.tmp")
    lit_txt = b.lit(b"beam_out/report.txt")
    lit_tmp_name = b.lit(b"report.tmp")
    lit_escape = b.lit(b"../escape")
    lit_abs = b.lit(b"/etc/passwd")
    lit_missing = b.lit(b"beam_out/missing.txt")
    lit_child_file = b.lit(b"child.txt")
    lit_sub_child = b.lit(b"sub/child.txt")
    lit_log = b.lit(b"beam w22 ok\n")
    lit_empty = b.lit(b"")
    lit_flush = b.lit([AtomRef("flush")])

    # Helper to assert X(0) == {error, ReasonAtom}; jumps to fail_lbl on mismatch
    def expect_err(reason: str, fail_lbl: int) -> None:
        b.is_tuple(fail_lbl, X(0))
        b.test_arity(fail_lbl, X(0), 2)
        b.get_tuple_element(X(0), 0, X(1))
        b.is_eq_exact(fail_lbl, X(1), A("error"))
        b.get_tuple_element(X(0), 1, X(1))
        b.is_eq_exact(fail_lbl, X(1), A(reason))

    # Helper to assert X(0) == {ok, Val} and extract Val into dst
    def expect_ok_elem(dst: Op, fail_lbl: int) -> None:
        b.is_tuple(fail_lbl, X(0))
        b.test_arity(fail_lbl, X(0), 2)
        b.get_tuple_element(X(0), 0, X(1))
        b.is_eq_exact(fail_lbl, X(1), A("ok"))
        b.get_tuple_element(X(0), 1, dst)

    # Helper to assert X(0) == {ok, {TypeAtom, SizeInt}}
    def expect_stat(kind: str, size: int, fail_lbl: int) -> None:
        expect_ok_elem(X(2), fail_lbl)
        b.is_tuple(fail_lbl, X(2))
        b.test_arity(fail_lbl, X(2), 2)
        b.get_tuple_element(X(2), 0, X(3))
        b.is_eq_exact(fail_lbl, X(3), A(kind))
        b.get_tuple_element(X(2), 1, X(3))
        b.is_eq_exact(fail_lbl, X(3), I(size))

    # ------------------------------------------------------------------
    # worker_hello/0: receive {From, hello, Data} -> verify -> reply
    # ------------------------------------------------------------------
    b.label(10)
    b.func_info("worker_hello", 0)
    b.label(11)
    b.allocate(1, 0)
    b.label(12)
    b.loop_rec(15, X(0))
    b.is_tuple(14, X(0))
    b.test_arity(14, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))  # From
    b.get_tuple_element(X(0), 1, X(2))  # tag
    b.is_eq_exact(14, X(2), A("hello"))
    b.get_tuple_element(X(0), 2, X(3))  # Data
    b.is_eq_exact(14, X(3), lit_hello_bytes)
    b.remove_message()
    b.move(X(1), X(0))
    b.test_heap(4, 1)
    b.put_tuple2(X(1), [A("ok"), A("hello"), lit_part1])
    b.send()
    b.move(A("ok"), X(0))
    b.deallocate(1)
    b.ret()
    b.label(14)
    b.loop_rec_end(12)
    b.label(15)
    b.wait(12)

    # ------------------------------------------------------------------
    # worker_cfg/0: receive {From, cfg, Data} -> verify -> reply
    # ------------------------------------------------------------------
    b.label(20)
    b.func_info("worker_cfg", 0)
    b.label(21)
    b.allocate(1, 0)
    b.label(22)
    b.loop_rec(25, X(0))
    b.is_tuple(24, X(0))
    b.test_arity(24, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))  # From
    b.get_tuple_element(X(0), 1, X(2))  # tag
    b.is_eq_exact(24, X(2), A("cfg"))
    b.get_tuple_element(X(0), 2, X(3))  # Data
    b.is_eq_exact(24, X(3), lit_cfg_bytes)
    b.remove_message()
    b.move(X(1), X(0))
    b.test_heap(4, 1)
    b.put_tuple2(X(1), [A("ok"), A("cfg"), lit_part2])
    b.send()
    b.move(A("ok"), X(0))
    b.deallocate(1)
    b.ret()
    b.label(24)
    b.loop_rec_end(22)
    b.label(25)
    b.wait(22)

    # ------------------------------------------------------------------
    # main/0
    # Y(0) = Self, Y(1) = HelloData/Part1, Y(2) = CfgData/Part2,
    # Y(3) = Ref1/Fd, Y(4) = Ref2, Y(5) = W1/Handle, Y(6) = W2/Handle
    # ------------------------------------------------------------------
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(7, 0)
    b.bif0("erlang", "self", Y(0))

    # Open & read hello.txt from Packages/1
    b.move(lit_hello_hash, X(0))
    b.call_ext(1, "rbt_cap", "pkg_open_bin")
    b.is_tuple(250, X(0))
    b.test_arity(250, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(250, X(1), A("ok"))
    b.get_tuple_element(X(0), 1, Y(5))  # hello handle
    b.get_tuple_element(X(0), 2, X(2))
    b.is_eq_exact(250, X(2), I(len(PAL_TEST_HELLO_BYTES)))

    b.move(Y(5), X(0))
    b.move(I(0), X(1))
    b.move(I(len(PAL_TEST_HELLO_BYTES)), X(2))
    b.call_ext(3, "rbt_cap", "pkg_read")
    b.is_eq_exact(250, X(0), lit_hello_bytes)
    b.move(X(0), Y(1))

    b.move(Y(5), X(0))
    b.call_ext(1, "rbt_cap", "pkg_close")
    b.is_eq_exact(250, X(0), A("ok"))

    # Open & read config.txt from Packages/1
    b.move(lit_config_hash, X(0))
    b.call_ext(1, "rbt_cap", "pkg_open_bin")
    b.is_tuple(250, X(0))
    b.test_arity(250, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(250, X(1), A("ok"))
    b.get_tuple_element(X(0), 1, Y(6))  # config handle
    b.get_tuple_element(X(0), 2, X(2))
    b.is_eq_exact(250, X(2), I(len(PAL_TEST_CONFIG_BYTES)))

    b.move(Y(6), X(0))
    b.move(I(0), X(1))
    b.move(I(len(PAL_TEST_CONFIG_BYTES)), X(2))
    b.call_ext(3, "rbt_cap", "pkg_read")
    b.is_eq_exact(250, X(0), lit_cfg_bytes)
    b.move(X(0), Y(2))

    b.move(Y(6), X(0))
    b.call_ext(1, "rbt_cap", "pkg_close")
    b.is_eq_exact(250, X(0), A("ok"))

    # Spawn & monitor worker_hello
    b.move(A("w22_vfs_actors"), X(0))
    b.move(A("worker_hello"), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "erlang", "spawn")
    b.move(X(0), Y(5))
    b.move(A("process"), X(0))
    b.move(Y(5), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(3))  # Ref1

    # Spawn & monitor worker_cfg
    b.move(A("w22_vfs_actors"), X(0))
    b.move(A("worker_cfg"), X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "erlang", "spawn")
    b.move(X(0), Y(6))
    b.move(A("process"), X(0))
    b.move(Y(6), X(1))
    b.call_ext(2, "erlang", "monitor")
    b.move(X(0), Y(4))  # Ref2

    # Send {Self, hello, HelloData} -> W1
    b.test_heap(4, 0)
    b.put_tuple2(X(1), [Y(0), A("hello"), Y(1)])
    b.move(Y(5), X(0))
    b.send()

    # Send {Self, cfg, CfgData} -> W2
    b.test_heap(4, 0)
    b.put_tuple2(X(1), [Y(0), A("cfg"), Y(2)])
    b.move(Y(6), X(0))
    b.send()

    # Selective receive {ok, hello, Part1} -> Y(1)
    b.label(110)
    b.loop_rec(112, X(0))
    b.is_tuple(111, X(0))
    b.test_arity(111, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(111, X(1), A("ok"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(111, X(1), A("hello"))
    b.get_tuple_element(X(0), 2, Y(1))
    b.remove_message()
    b.jump(113)
    b.label(111)
    b.loop_rec_end(110)
    b.label(112)
    b.wait(110)
    b.label(113)

    # Selective receive {ok, cfg, Part2} -> Y(2)
    b.label(114)
    b.loop_rec(116, X(0))
    b.is_tuple(115, X(0))
    b.test_arity(115, X(0), 3)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(115, X(1), A("ok"))
    b.get_tuple_element(X(0), 1, X(1))
    b.is_eq_exact(115, X(1), A("cfg"))
    b.get_tuple_element(X(0), 2, Y(2))
    b.remove_message()
    b.jump(117)
    b.label(115)
    b.loop_rec_end(114)
    b.label(116)
    b.wait(114)
    b.label(117)

    # Cleanly demonitor both workers (flush any pending DOWN)
    b.move(Y(3), X(0))
    b.move(lit_flush, X(1))
    b.call_ext(2, "erlang", "demonitor")
    b.is_atom(250, X(0))

    b.move(Y(4), X(0))
    b.move(lit_flush, X(1))
    b.call_ext(2, "erlang", "demonitor")
    b.is_atom(250, X(0))

    # mkdir("beam_out")
    b.move(I(3), X(0))
    b.move(lit_dir, X(1))
    b.call_ext(2, "rbt_vfs", "mkdir")
    b.is_eq_exact(250, X(0), A("ok"))

    # Verify traversal escape "../escape" returns {error, eperm}
    b.move(I(3), X(0))
    b.move(lit_escape, X(1))
    b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open")
    expect_err("eperm", 250)

    b.move(I(3), X(0))
    b.move(lit_escape, X(1))
    b.call_ext(2, "rbt_vfs", "stat")
    expect_err("eperm", 250)

    # Verify missing file returns {error, enoent}
    b.move(I(3), X(0))
    b.move(lit_missing, X(1))
    b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open")
    expect_err("enoent", 250)

    # Open "beam_out/report.tmp" for R|W (rights = 3)
    b.move(I(3), X(0))
    b.move(lit_tmp, X(1))
    b.move(I(3), X(2))
    b.call_ext(3, "rbt_vfs", "open")
    expect_ok_elem(Y(3), 250)  # Fd

    # Write iodata [Part1, Part2] (43 bytes)
    b.test_heap(4, 0)
    b.put_list(Y(2), NIL(), X(1))
    b.put_list(Y(1), X(1), X(1))
    b.move(Y(3), X(0))
    b.call_ext(2, "rbt_vfs", "write")
    expect_ok_elem(X(2), 250)
    b.is_eq_exact(250, X(2), I(len(full_bytes)))

    # Close Fd
    b.move(Y(3), X(0))
    b.call_ext(1, "rbt_vfs", "close")
    b.is_eq_exact(250, X(0), A("ok"))

    # Stale handle read/close -> {error, ebadf}
    b.move(Y(3), X(0))
    b.move(I(8), X(1))
    b.call_ext(2, "rbt_vfs", "read")
    expect_err("ebadf", 250)

    b.move(Y(3), X(0))
    b.call_ext(1, "rbt_vfs", "close")
    expect_err("ebadf", 250)

    # List "beam_out" -> {ok, [{<<"report.tmp">>, file, 43}]}
    b.move(I(3), X(0))
    b.move(lit_dir, X(1))
    b.call_ext(2, "rbt_vfs", "list")
    expect_ok_elem(X(2), 250)
    b.get_list(X(2), X(3), X(4))
    b.is_nil(250, X(4))
    b.is_tuple(250, X(3))
    b.test_arity(250, X(3), 3)
    b.get_tuple_element(X(3), 0, X(4))
    b.is_eq_exact(250, X(4), lit_tmp_name)
    b.get_tuple_element(X(3), 1, X(4))
    b.is_eq_exact(250, X(4), A("file"))
    b.get_tuple_element(X(3), 2, X(4))
    b.is_eq_exact(250, X(4), I(len(full_bytes)))

    # Rename "beam_out/report.tmp" -> "beam_out/report.txt"
    b.move(I(3), X(0))
    b.move(lit_tmp, X(1))
    b.move(lit_txt, X(2))
    b.call_ext(3, "rbt_vfs", "rename")
    b.is_eq_exact(250, X(0), A("ok"))

    # Verify old path enoent, new path {file, 43}
    b.move(I(3), X(0))
    b.move(lit_tmp, X(1))
    b.call_ext(2, "rbt_vfs", "stat")
    expect_err("enoent", 250)

    b.move(I(3), X(0))
    b.move(lit_txt, X(1))
    b.call_ext(2, "rbt_vfs", "stat")
    expect_stat("file", len(full_bytes), 250)

    # Open "beam_out/report.txt" R|W, read 43 bytes, truncate to 21 bytes, close
    b.move(I(3), X(0))
    b.move(lit_txt, X(1))
    b.move(I(3), X(2))
    b.call_ext(3, "rbt_vfs", "open")
    expect_ok_elem(Y(3), 250)

    b.move(Y(3), X(0))
    b.move(I(64), X(1))
    b.call_ext(2, "rbt_vfs", "read")
    expect_ok_elem(X(2), 250)
    b.is_eq_exact(250, X(2), lit_full)

    b.move(I(3), X(0))
    b.move(Y(3), X(1))
    b.move(I(len(trunc_bytes)), X(2))
    b.call_ext(3, "rbt_vfs", "truncate")
    b.is_eq_exact(250, X(0), A("ok"))

    b.move(Y(3), X(0))
    b.call_ext(1, "rbt_vfs", "close")
    b.is_eq_exact(250, X(0), A("ok"))

    # Re-open read-only, verify 21 bytes + EOF, close, stat
    b.move(I(3), X(0))
    b.move(lit_txt, X(1))
    b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open")
    expect_ok_elem(Y(3), 250)

    b.move(Y(3), X(0))
    b.move(I(64), X(1))
    b.call_ext(2, "rbt_vfs", "read")
    expect_ok_elem(X(2), 250)
    b.is_eq_exact(250, X(2), lit_trunc)

    b.move(Y(3), X(0))
    b.move(I(16), X(1))
    b.call_ext(2, "rbt_vfs", "read")
    expect_ok_elem(X(2), 250)
    b.is_eq_exact(250, X(2), lit_empty)

    b.move(Y(3), X(0))
    b.call_ext(1, "rbt_vfs", "close")
    b.is_eq_exact(250, X(0), A("ok"))

    b.move(I(3), X(0))
    b.move(lit_txt, X(1))
    b.call_ext(2, "rbt_vfs", "stat")
    expect_stat("file", len(trunc_bytes), 250)

    # Log completion via log_cap
    b.move(lit_log, X(0))
    b.call_ext(1, "rbt_cap", "log")
    b.is_eq_exact(250, X(0), A("ok"))

    # Return {ok, 2222}
    b.test_heap(3, 0)
    b.put_tuple2(X(0), [A("ok"), I(2222)])
    b.deallocate(7)
    b.ret()

    # ------------------------------------------------------------------
    # neg_eperm/0: bad caps, traversal, absolute path, truncate cap mismatch
    # ------------------------------------------------------------------
    b.label(30)
    b.func_info("neg_eperm", 0)
    b.label(31)
    b.allocate(1, 0)
    # cap = 0
    b.move(I(0), X(0)); b.move(lit_tmp, X(1)); b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_err("eperm", 250)
    # unknown cap = 99
    b.move(I(99), X(0)); b.move(lit_tmp, X(1)); b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_err("eperm", 250)
    # traversal "../escape"
    b.move(I(3), X(0)); b.move(lit_escape, X(1)); b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_err("eperm", 250)
    # absolute "/etc/passwd"
    b.move(I(3), X(0)); b.move(lit_abs, X(1)); b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_err("eperm", 250)
    # open real file on cap 3, try truncate with cap 4 -> eperm
    b.move(I(3), X(0)); b.move(lit_tmp, X(1)); b.move(I(3), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_ok_elem(Y(0), 250)
    b.move(I(4), X(0)); b.move(Y(0), X(1)); b.move(I(0), X(2))
    b.call_ext(3, "rbt_vfs", "truncate"); expect_err("eperm", 250)
    b.move(Y(0), X(0)); b.call_ext(1, "rbt_vfs", "close"); b.is_eq_exact(250, X(0), A("ok"))
    b.test_heap(3, 0); b.put_tuple2(X(0), [A("ok"), A("eperm_ok")])
    b.deallocate(1); b.ret()

    # ------------------------------------------------------------------
    # neg_enoent/0
    # ------------------------------------------------------------------
    b.label(40)
    b.func_info("neg_enoent", 0)
    b.label(41)
    b.allocate(1, 0)
    b.move(I(3), X(0)); b.move(lit_missing, X(1)); b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_err("enoent", 250)
    b.move(I(3), X(0)); b.move(lit_missing, X(1))
    b.call_ext(2, "rbt_vfs", "stat"); expect_err("enoent", 250)
    b.move(I(3), X(0)); b.move(lit_missing, X(1))
    b.call_ext(2, "rbt_vfs", "list"); expect_err("enoent", 250)
    b.move(I(3), X(0)); b.move(lit_missing, X(1)); b.move(lit_txt, X(2))
    b.call_ext(3, "rbt_vfs", "rename"); expect_err("enoent", 250)
    b.move(I(3), X(0)); b.move(lit_missing, X(1))
    b.call_ext(2, "rbt_vfs", "unlink"); expect_err("enoent", 250)
    b.test_heap(3, 0); b.put_tuple2(X(0), [A("ok"), A("enoent_ok")])
    b.deallocate(1); b.ret()

    # ------------------------------------------------------------------
    # neg_enomem/0: grandchild cap (5) has 32-byte quota; writing 43 bytes -> enomem
    # ------------------------------------------------------------------
    b.label(50)
    b.func_info("neg_enomem", 0)
    b.label(51)
    b.allocate(1, 0)
    b.move(I(5), X(0)); b.move(lit_child_file, X(1)); b.move(I(3), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_ok_elem(Y(0), 250)
    b.move(Y(0), X(0)); b.move(lit_full, X(1))
    b.call_ext(2, "rbt_vfs", "write"); expect_err("enomem", 250)
    b.move(Y(0), X(0)); b.call_ext(1, "rbt_vfs", "close"); b.is_eq_exact(250, X(0), A("ok"))
    b.test_heap(3, 0); b.put_tuple2(X(0), [A("ok"), A("enomem_ok")])
    b.deallocate(1); b.ret()

    # ------------------------------------------------------------------
    # neg_ebadf/0: bogus handles on read/write/truncate/close
    # ------------------------------------------------------------------
    b.label(60)
    b.func_info("neg_ebadf", 0)
    b.label(61)
    b.allocate(1, 0)
    b.move(I(999), X(0)); b.move(I(8), X(1))
    b.call_ext(2, "rbt_vfs", "read"); expect_err("ebadf", 250)
    b.move(I(999), X(0)); b.move(lit_empty, X(1))
    b.call_ext(2, "rbt_vfs", "write"); expect_err("ebadf", 250)
    b.move(I(3), X(0)); b.move(I(999), X(1)); b.move(I(0), X(2))
    b.call_ext(3, "rbt_vfs", "truncate"); expect_err("ebadf", 250)
    b.move(I(999), X(0))
    b.call_ext(1, "rbt_vfs", "close"); expect_err("ebadf", 250)
    b.test_heap(3, 0); b.put_tuple2(X(0), [A("ok"), A("ebadf_ok")])
    b.deallocate(1); b.ret()

    # ------------------------------------------------------------------
    # neg_revoke/0: revoke child cap 4, verify cap 4 & grandchild 5 return revoked
    # ------------------------------------------------------------------
    b.label(70)
    b.func_info("neg_revoke", 0)
    b.label(71)
    b.allocate(1, 0)
    b.move(I(4), X(0)); b.call_ext(1, "rbt_vfs", "revoke"); b.is_eq_exact(250, X(0), A("ok"))
    b.move(I(4), X(0)); b.move(lit_child_file, X(1)); b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_err("revoked", 250)
    b.move(I(5), X(0)); b.move(lit_empty, X(1))
    b.call_ext(2, "rbt_vfs", "stat"); expect_err("revoked", 250)
    b.test_heap(3, 0); b.put_tuple2(X(0), [A("ok"), A("revoke_ok")])
    b.deallocate(1); b.ret()

    # ------------------------------------------------------------------
    # neg_unknown/0: unknown rbt_vfs function -> cap_denied
    # ------------------------------------------------------------------
    b.label(80)
    b.func_info("neg_unknown", 0)
    b.label(81)
    b.move(I(1), X(0))
    b.call_ext_only(1, "rbt_vfs", "nope")

    # ------------------------------------------------------------------
    # test_unlink/0: create, stat, unlink, stat -> enoent
    # ------------------------------------------------------------------
    b.label(90)
    b.func_info("test_unlink", 0)
    b.label(91)
    b.allocate(1, 0)
    b.move(I(3), X(0)); b.move(lit_child_file, X(1)); b.move(I(3), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_ok_elem(Y(0), 250)
    b.move(Y(0), X(0)); b.move(lit_hello_bytes, X(1))
    b.call_ext(2, "rbt_vfs", "write"); expect_ok_elem(X(2), 250)
    b.move(Y(0), X(0)); b.call_ext(1, "rbt_vfs", "close"); b.is_eq_exact(250, X(0), A("ok"))
    b.move(I(3), X(0)); b.move(lit_child_file, X(1))
    b.call_ext(2, "rbt_vfs", "stat"); expect_stat("file", len(PAL_TEST_HELLO_BYTES), 250)
    b.move(I(3), X(0)); b.move(lit_child_file, X(1))
    b.call_ext(2, "rbt_vfs", "unlink"); b.is_eq_exact(250, X(0), A("ok"))
    b.move(I(3), X(0)); b.move(lit_child_file, X(1))
    b.call_ext(2, "rbt_vfs", "stat"); expect_err("enoent", 250)
    b.test_heap(3, 0); b.put_tuple2(X(0), [A("ok"), A("unlink_ok")])
    b.deallocate(1); b.ret()

    # ------------------------------------------------------------------
    # test_child_cap/0: write via child cap 4, read back via root cap 3 ("sub/child.txt")
    # ------------------------------------------------------------------
    b.label(100)
    b.func_info("test_child_cap", 0)
    b.label(101)
    b.allocate(1, 0)
    b.move(I(4), X(0)); b.move(lit_child_file, X(1)); b.move(I(3), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_ok_elem(Y(0), 250)
    b.move(Y(0), X(0)); b.move(lit_hello_bytes, X(1))
    b.call_ext(2, "rbt_vfs", "write"); expect_ok_elem(X(2), 250)
    b.move(Y(0), X(0)); b.call_ext(1, "rbt_vfs", "close"); b.is_eq_exact(250, X(0), A("ok"))
    b.move(I(3), X(0)); b.move(lit_sub_child, X(1)); b.move(I(1), X(2))
    b.call_ext(3, "rbt_vfs", "open"); expect_ok_elem(Y(0), 250)
    b.move(Y(0), X(0)); b.move(I(32), X(1))
    b.call_ext(2, "rbt_vfs", "read"); expect_ok_elem(X(2), 250)
    b.is_eq_exact(250, X(2), lit_hello_bytes)
    b.move(Y(0), X(0)); b.call_ext(1, "rbt_vfs", "close"); b.is_eq_exact(250, X(0), A("ok"))
    b.test_heap(3, 0); b.put_tuple2(X(0), [A("ok"), A("child_ok")])
    b.deallocate(1); b.ret()

    # Common failure exit
    b.label(250)
    b.badmatch(X(0))

    b.int_code_end()
    return b.build()


def build_w23_maps_keymerge() -> bytes:
    """Wave 23: maps:{intersect/2, merge_with/3, intersect_with/3} and lists:{keymerge/3, ukeymerge/3}."""
    b = BeamBuilder("w23_maps_keymerge")
    A = b.A

    # Compact labels (<= 240, under BEAM_MAX_LABELS=256)
    b.export("main", 0, 2)
    b.export("tail_intersect", 2, 20)
    b.export("tail_merge_with", 3, 24)
    b.export("tail_intersect_with", 3, 28)
    b.export("tail_keymerge", 3, 32)
    b.export("tail_ukeymerge", 3, 36)
    b.export("grow_merge_with", 0, 40)
    b.export("grow_keymerge", 0, 44)
    b.export("preempt_main", 0, 48)
    b.export("peer_worker", 1, 52)
    b.export("badmap_intersect1", 0, 60)
    b.export("badmap_intersect2", 0, 64)
    b.export("badmap_merge_with1", 0, 68)
    b.export("badmap_merge_with2", 0, 72)
    b.export("badmap_intersect_with1", 0, 76)
    b.export("badmap_intersect_with2", 0, 80)
    b.export("badarg_merge_with_nonfun", 0, 84)
    b.export("badarg_merge_with_badarity", 0, 88)
    b.export("badarg_merge_with_nontail", 0, 92)
    b.export("badarg_intersect_with_nonfun", 0, 96)
    b.export("badarg_intersect_with_badarity", 0, 100)
    b.export("badarg_intersect_with_nontail", 0, 104)
    b.export("fun_crash_merge_with", 0, 108)
    b.export("fun_crash_intersect_with", 0, 112)
    b.export("badarg_keymerge_pos0", 0, 116)
    b.export("badarg_keymerge_atompos", 0, 120)
    b.export("badarg_keymerge_nontuple", 0, 124)
    b.export("badarg_keymerge_short", 0, 128)
    b.export("badarg_ukeymerge_nontuple", 0, 132)
    b.export("unknown_maps_intersect3", 0, 136)
    b.export("unknown_maps_merge_with2", 0, 140)
    b.export("unknown_lists_keymerge2", 0, 144)
    b.export("unknown_lists_ukeymerge2", 0, 148)
    b.export("merge_with_syslimit", 0, 152)
    b.export("burn", 1, 190)

    # Literals (compact: well under BEAM_MAX_LIT_WORDS=128)
    lit_empty = b.lit({})
    lit_m1 = b.lit({AtomRef("a"): 1, AtomRef("b"): 2, AtomRef("c"): 3})
    lit_m2 = b.lit({AtomRef("b"): 20, AtomRef("c"): 30, AtomRef("d"): 40})
    lit_disjoint1 = b.lit({AtomRef("x"): 10, AtomRef("y"): 20})
    lit_disjoint2 = b.lit({AtomRef("p"): 30, AtomRef("q"): 40})

    # Keymerge literals
    lit_km1 = b.lit([(1, AtomRef("a")), (3, AtomRef("b")), (5, AtomRef("c"))])
    lit_km2 = b.lit([(2, AtomRef("x")), (3, AtomRef("y")), (6, AtomRef("z"))])
    # Keypos=2 mixed arities and cross-type keys
    lit_km_pos2_a = b.lit([(AtomRef("l1"), 1), (AtomRef("l1"), AtomRef("m"), AtomRef("extra"))])
    lit_km_pos2_b = b.lit([(AtomRef("l2"), 2), (AtomRef("l2"), AtomRef("m"))])
    lit_bad_nontup = b.lit([(1, AtomRef("a")), AtomRef("oops")])
    lit_bad_short = b.lit([(1,)])
    lit_grow_m1 = b.lit({i: i for i in range(1, 9)})
    lit_grow_m2 = b.lit({i: i * 10 for i in range(1, 9)})

    # Lambdas (FunT)
    f_add_bias = b.fun_entry("f_add_bias", 3, 171, 1)  # env: Bias; V1 + V2 + Bias
    f_sum_kv = b.fun_entry("f_sum_kv", 3, 173, 0)      # fun(_K, V1, V2) -> V1 + V2
    f_crash3 = b.fun_entry("f_crash3", 3, 175, 0)      # fun(_, _, _) -> badmatch
    f_id2 = b.fun_entry("f_id2", 2, 177, 0)            # fun(A, _B) -> A
    f_grow3 = b.fun_entry("f_grow3", 3, 179, 0)        # burn heap + V1 + V2
    f_preempt3 = b.fun_entry("f_preempt3", 3, 181, 1)  # env: Peer; send {k, K}, return V1 + V2
    f_check_key = b.fun_entry("f_check_key", 3, 183, 0)  # fun(b, V1, V2) -> V1 + V2; (c, V1, V2) -> V1 + V2

    # ------------------------------------------------------------------
    # main/0 -> {ok, 2323}
    # ------------------------------------------------------------------
    b.label(1)
    b.func_info("main", 0)
    b.label(2)
    b.allocate(2, 0)

    # 1. maps:intersect/2: empty, disjoint, overlap (Map2 wins), immutability
    b.move(lit_empty, X(0))
    b.move(lit_m1, X(1))
    b.call_ext(2, "maps", "intersect")
    b.is_eq_exact(250, X(0), lit_empty)

    b.move(lit_m1, X(0))
    b.move(lit_empty, X(1))
    b.call_ext(2, "maps", "intersect")
    b.is_eq_exact(250, X(0), lit_empty)

    b.move(lit_disjoint1, X(0))
    b.move(lit_disjoint2, X(1))
    b.call_ext(2, "maps", "intersect")
    b.is_eq_exact(250, X(0), lit_empty)

    b.move(lit_m1, X(0))
    b.move(lit_m2, X(1))
    b.call_ext(2, "maps", "intersect")
    b.move(X(0), Y(0))
    b.bif1(250, "erlang", "map_size", Y(0), X(1))
    b.is_eq_exact(250, X(1), I(2))
    b.move(A("b"), X(0)); b.move(Y(0), X(1)); b.call_ext(2, "maps", "get"); b.is_eq_exact(250, X(0), I(20))
    b.move(A("c"), X(0)); b.move(Y(0), X(1)); b.call_ext(2, "maps", "get"); b.is_eq_exact(250, X(0), I(30))

    # Immutability check on lit_m1
    b.move(A("a"), X(0))
    b.move(lit_m1, X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(250, X(0), I(1))

    # 2. maps:merge_with/3: empty/disjoint never invoke combiner, overlap uses env Bias=7
    b.make_fun3(f_crash3, X(0), [])
    b.move(lit_empty, X(1))
    b.move(lit_m2, X(2))
    b.call_ext(3, "maps", "merge_with")
    b.is_eq_exact(250, X(0), lit_m2)

    b.make_fun3(f_crash3, X(0), [])
    b.move(lit_m1, X(1))
    b.move(lit_empty, X(2))
    b.call_ext(3, "maps", "merge_with")
    b.is_eq_exact(250, X(0), lit_m1)

    b.make_fun3(f_crash3, X(0), [])
    b.move(lit_disjoint1, X(1))
    b.move(lit_disjoint2, X(2))
    b.call_ext(3, "maps", "merge_with")
    b.bif1(250, "erlang", "map_size", X(0), X(1))
    b.is_eq_exact(250, X(1), I(4))

    b.make_fun3(f_add_bias, X(0), [I(7)])
    b.move(lit_m1, X(1))
    b.move(lit_m2, X(2))
    b.call_ext(3, "maps", "merge_with")
    b.move(X(0), Y(0))
    b.bif1(250, "erlang", "map_size", Y(0), X(1))
    b.is_eq_exact(250, X(1), I(4))
    b.move(A("a"), X(0)); b.move(Y(0), X(1)); b.call_ext(2, "maps", "get"); b.is_eq_exact(250, X(0), I(1))
    b.move(A("b"), X(0)); b.move(Y(0), X(1)); b.call_ext(2, "maps", "get"); b.is_eq_exact(250, X(0), I(29))
    b.move(A("c"), X(0)); b.move(Y(0), X(1)); b.call_ext(2, "maps", "get"); b.is_eq_exact(250, X(0), I(40))
    b.move(A("d"), X(0)); b.move(Y(0), X(1)); b.call_ext(2, "maps", "get"); b.is_eq_exact(250, X(0), I(40))

    # Immutability check on lit_m1 / lit_m2
    b.move(A("b"), X(0))
    b.move(lit_m1, X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(250, X(0), I(2))
    b.move(A("b"), X(0))
    b.move(lit_m2, X(1))
    b.call_ext(2, "maps", "get")
    b.is_eq_exact(250, X(0), I(20))

    # 3. maps:intersect_with/3: empty/disjoint never invoke combiner, overlap passes key
    b.make_fun3(f_crash3, X(0), [])
    b.move(lit_empty, X(1))
    b.move(lit_m2, X(2))
    b.call_ext(3, "maps", "intersect_with")
    b.is_eq_exact(250, X(0), lit_empty)

    b.make_fun3(f_crash3, X(0), [])
    b.move(lit_disjoint1, X(1))
    b.move(lit_disjoint2, X(2))
    b.call_ext(3, "maps", "intersect_with")
    b.is_eq_exact(250, X(0), lit_empty)

    b.make_fun3(f_check_key, X(0), [])
    b.move(lit_m1, X(1))
    b.move(lit_m2, X(2))
    b.call_ext(3, "maps", "intersect_with")
    b.move(X(0), Y(0))
    b.bif1(250, "erlang", "map_size", Y(0), X(1))
    b.is_eq_exact(250, X(1), I(2))
    b.move(A("b"), X(0)); b.move(Y(0), X(1)); b.call_ext(2, "maps", "get"); b.is_eq_exact(250, X(0), I(22))
    b.move(A("c"), X(0)); b.move(Y(0), X(1)); b.call_ext(2, "maps", "get"); b.is_eq_exact(250, X(0), I(33))

    def check_key_vals(list_reg: Op, expected_pairs: list[tuple[int, str]]) -> None:
        b.move(list_reg, X(3))
        for k, v_atom in expected_pairs:
            b.is_ne_exact(250, X(3), NIL())
            b.get_list(X(3), X(4), X(3))
            b.get_tuple_element(X(4), 0, X(5))
            b.is_eq_exact(250, X(5), I(k))
            b.get_tuple_element(X(4), 1, X(5))
            b.is_eq_exact(250, X(5), A(v_atom))
        b.is_nil(250, X(3))

    # 4. lists:keymerge/3: empty, stable L1-first, keypos=2 mixed arities
    b.move(I(1), X(0))
    b.move(NIL(), X(1))
    b.move(lit_km2, X(2))
    b.call_ext(3, "lists", "keymerge")
    b.is_eq_exact(250, X(0), lit_km2)

    b.move(I(1), X(0))
    b.move(lit_km1, X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "lists", "keymerge")
    b.is_eq_exact(250, X(0), lit_km1)

    b.move(I(1), X(0))
    b.move(lit_km1, X(1))
    b.move(lit_km2, X(2))
    b.call_ext(3, "lists", "keymerge")
    check_key_vals(X(0), [(1, "a"), (2, "x"), (3, "b"), (3, "y"), (5, "c"), (6, "z")])

    b.move(I(2), X(0))
    b.move(lit_km_pos2_a, X(1))
    b.move(lit_km_pos2_b, X(2))
    b.call_ext(3, "lists", "keymerge")
    b.bif1(250, "erlang", "length", X(0), X(1))
    b.is_eq_exact(250, X(1), I(4))
    b.get_list(X(0), X(4), X(3)); b.get_tuple_element(X(4), 1, X(5)); b.is_eq_exact(250, X(5), I(1))
    b.get_list(X(3), X(4), X(3)); b.get_tuple_element(X(4), 1, X(5)); b.is_eq_exact(250, X(5), I(2))
    b.get_list(X(3), X(4), X(3)); b.test_arity(250, X(4), 3); b.get_tuple_element(X(4), 1, X(5)); b.is_eq_exact(250, X(5), A("m"))
    b.get_list(X(3), X(4), X(3)); b.test_arity(250, X(4), 2); b.get_tuple_element(X(4), 1, X(5)); b.is_eq_exact(250, X(5), A("m"))
    b.is_nil(250, X(3))

    # 5. lists:ukeymerge/3: empty, dedup L1-wins, keypos=2 mixed arities
    b.move(I(1), X(0))
    b.move(NIL(), X(1))
    b.move(lit_km2, X(2))
    b.call_ext(3, "lists", "ukeymerge")
    b.is_eq_exact(250, X(0), lit_km2)

    b.move(I(1), X(0))
    b.move(lit_km1, X(1))
    b.move(NIL(), X(2))
    b.call_ext(3, "lists", "ukeymerge")
    b.is_eq_exact(250, X(0), lit_km1)

    b.move(I(1), X(0))
    b.move(lit_km1, X(1))
    b.move(lit_km2, X(2))
    b.call_ext(3, "lists", "ukeymerge")
    check_key_vals(X(0), [(1, "a"), (2, "x"), (3, "b"), (5, "c"), (6, "z")])

    b.move(I(2), X(0))
    b.move(lit_km_pos2_a, X(1))
    b.move(lit_km_pos2_b, X(2))
    b.call_ext(3, "lists", "ukeymerge")
    b.bif1(250, "erlang", "length", X(0), X(1))
    b.is_eq_exact(250, X(1), I(3))
    b.get_list(X(0), X(4), X(3)); b.get_tuple_element(X(4), 1, X(5)); b.is_eq_exact(250, X(5), I(1))
    b.get_list(X(3), X(4), X(3)); b.get_tuple_element(X(4), 1, X(5)); b.is_eq_exact(250, X(5), I(2))
    b.get_list(X(3), X(4), X(3)); b.test_arity(250, X(4), 3); b.get_tuple_element(X(4), 1, X(5)); b.is_eq_exact(250, X(5), A("m"))
    b.is_nil(250, X(3))

    b.test_heap(3, 0)
    b.put_tuple2(X(0), [A("ok"), I(2323)])
    b.deallocate(2)
    b.ret()

    # Tail helpers for host zero-alloc / direct tests
    b.label(19)
    b.func_info("tail_intersect", 2)
    b.label(20)
    b.call_ext_only(2, "maps", "intersect")

    b.label(23)
    b.func_info("tail_merge_with", 3)
    b.label(24)
    b.call_ext_only(3, "maps", "merge_with")

    b.label(27)
    b.func_info("tail_intersect_with", 3)
    b.label(28)
    b.call_ext_only(3, "maps", "intersect_with")

    b.label(31)
    b.func_info("tail_keymerge", 3)
    b.label(32)
    b.call_ext_only(3, "lists", "keymerge")

    b.label(35)
    b.func_info("tail_ukeymerge", 3)
    b.label(36)
    b.call_ext_only(3, "lists", "ukeymerge")

    # grow_merge_with/0 -> {ok, 858} (sum of 1..12 = 78, * 11 = 858)
    b.label(39)
    b.func_info("grow_merge_with", 0)
    b.label(40)
    b.allocate(1, 0)
    b.make_fun3(f_grow3, X(0), [])
    b.move(lit_grow_m1, X(1))
    b.move(lit_grow_m2, X(2))
    b.call_ext(3, "maps", "merge_with")
    b.call_ext(1, "maps", "values")
    b.call_ext(1, "lists", "sum")
    b.is_eq_exact(250, X(0), I(396))
    b.test_heap(3, 1)
    b.put_tuple2(X(0), [A("ok"), X(0)])
    b.deallocate(1)
    b.ret()

    # grow_keymerge/0 -> {ok, 2324}
    b.label(43)
    b.func_info("grow_keymerge", 0)
    b.label(44)
    b.allocate(1, 0)
    b.move(I(110), X(0))
    b.call(1, 190)  # burn(110) keeps 550 words live -> forces GC + arena growth
    b.move(X(0), Y(0))
    b.move(I(1), X(0))
    b.move(lit_km1, X(1))
    b.move(lit_km2, X(2))
    b.call_ext(3, "lists", "keymerge")
    check_key_vals(X(0), [(1, "a"), (2, "x"), (3, "b"), (3, "y"), (5, "c"), (6, "z")])
    b.move(I(1), X(0))
    b.move(lit_km1, X(1))
    b.move(lit_km2, X(2))
    b.call_ext(3, "lists", "ukeymerge")
    check_key_vals(X(0), [(1, "a"), (2, "x"), (3, "b"), (5, "c"), (6, "z")])
    b.bif1(250, "erlang", "length", Y(0), X(0))
    b.is_eq_exact(250, X(0), I(110))
    b.test_heap(3, 0)
    b.put_tuple2(X(0), [A("ok"), I(2324)])
    b.deallocate(1)
    b.ret()

    # preempt_main/0 -> spawns peer_worker(Self), runs merge_with sending each conflict key
    b.label(47)
    b.func_info("preempt_main", 0)
    b.label(48)
    b.allocate(2, 0)
    b.bif0("erlang", "self", Y(0))
    b.test_heap(2, 0)
    b.move(A("w23_maps_keymerge"), X(0))
    b.move(A("peer_worker"), X(1))
    b.put_list(Y(0), NIL(), X(2))
    b.call_ext(3, "erlang", "spawn")
    b.move(X(0), Y(1))
    b.make_fun3(f_preempt3, X(0), [Y(1)])
    b.move(lit_grow_m1, X(1))
    b.move(lit_grow_m2, X(2))
    b.call_ext(3, "maps", "merge_with")
    b.call_ext(1, "maps", "values")
    b.call_ext(1, "lists", "sum")
    b.is_eq_exact(250, X(0), I(396))
    b.test_heap(3, 0)
    b.put_tuple2(X(1), [A("done"), Y(0)])
    b.move(Y(1), X(0))
    b.send()
    b.label(57)
    b.loop_rec(50, X(0))
    b.is_tuple(49, X(0))
    b.test_arity(49, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(49, X(1), A("peer_ok"))
    b.get_tuple_element(X(0), 1, X(1))
    b.remove_message()
    b.test_heap(3, 2)
    b.put_tuple2(X(0), [A("ok"), X(1)])
    b.deallocate(2)
    b.ret()
    b.label(49)
    b.loop_rec_end(57)
    b.label(50)
    b.wait(57)

    # peer_worker(Parent) -> counts {k, _} messages until {done, Parent}
    b.label(51)
    b.func_info("peer_worker", 1)
    b.label(52)
    b.allocate(2, 1)
    b.move(X(0), Y(0))
    b.move(I(0), Y(1))
    b.label(53)
    b.loop_rec(56, X(0))
    b.is_tuple(55, X(0))
    b.test_arity(55, X(0), 2)
    b.get_tuple_element(X(0), 0, X(1))
    b.is_eq_exact(54, X(1), A("k"))
    b.remove_message()
    b.gc_bif2(250, 2, "erlang", "+", Y(1), I(1), Y(1))
    b.jump(53)
    b.label(54)
    b.is_eq_exact(55, X(1), A("done"))
    b.remove_message()
    b.test_heap(3, 0)
    b.put_tuple2(X(1), [A("peer_ok"), Y(1)])
    b.move(Y(0), X(0))
    b.send()
    b.move(A("ok"), X(0))
    b.deallocate(2)
    b.ret()
    b.label(55)
    b.loop_rec_end(53)
    b.label(56)
    b.wait(53)

    # Negative / error tests
    b.label(59); b.func_info("badmap_intersect1", 0); b.label(60)
    b.move(I(42), X(0)); b.move(lit_m1, X(1)); b.call_ext_only(2, "maps", "intersect")

    b.label(63); b.func_info("badmap_intersect2", 0); b.label(64)
    b.move(lit_m1, X(0)); b.move(A("nope"), X(1)); b.call_ext_only(2, "maps", "intersect")

    b.label(67); b.func_info("badmap_merge_with1", 0); b.label(68)
    b.make_fun3(f_sum_kv, X(0), []); b.move(I(9), X(1)); b.move(lit_m2, X(2))
    b.call_ext_only(3, "maps", "merge_with")

    b.label(71); b.func_info("badmap_merge_with2", 0); b.label(72)
    b.make_fun3(f_sum_kv, X(0), []); b.move(lit_m1, X(1)); b.move(A("bad"), X(2))
    b.call_ext_only(3, "maps", "merge_with")

    b.label(75); b.func_info("badmap_intersect_with1", 0); b.label(76)
    b.make_fun3(f_sum_kv, X(0), []); b.move(I(9), X(1)); b.move(lit_m2, X(2))
    b.call_ext_only(3, "maps", "intersect_with")

    b.label(79); b.func_info("badmap_intersect_with2", 0); b.label(80)
    b.make_fun3(f_sum_kv, X(0), []); b.move(lit_m1, X(1)); b.move(A("bad"), X(2))
    b.call_ext_only(3, "maps", "intersect_with")

    b.label(83); b.func_info("badarg_merge_with_nonfun", 0); b.label(84)
    b.move(I(1), X(0)); b.move(I(2), X(1)); b.move(I(3), X(2))
    b.call_ext_only(3, "maps", "merge_with")

    b.label(87); b.func_info("badarg_merge_with_badarity", 0); b.label(88)
    b.make_fun3(f_id2, X(0), []); b.move(lit_empty, X(1)); b.move(lit_empty, X(2))
    b.call_ext_only(3, "maps", "merge_with")

    b.label(91); b.func_info("badarg_merge_with_nontail", 0); b.label(92)
    b.make_fun3(f_sum_kv, X(0), []); b.move(lit_m1, X(1)); b.move(lit_m2, X(2))
    b.gc_bif3(0, 3, "maps", "merge_with", X(0), X(1), X(2), X(0))
    b.ret()

    b.label(95); b.func_info("badarg_intersect_with_nonfun", 0); b.label(96)
    b.move(I(1), X(0)); b.move(I(2), X(1)); b.move(I(3), X(2))
    b.call_ext_only(3, "maps", "intersect_with")

    b.label(99); b.func_info("badarg_intersect_with_badarity", 0); b.label(100)
    b.make_fun3(f_id2, X(0), []); b.move(lit_empty, X(1)); b.move(lit_empty, X(2))
    b.call_ext_only(3, "maps", "intersect_with")

    b.label(103); b.func_info("badarg_intersect_with_nontail", 0); b.label(104)
    b.make_fun3(f_sum_kv, X(0), []); b.move(lit_m1, X(1)); b.move(lit_m2, X(2))
    b.gc_bif3(0, 3, "maps", "intersect_with", X(0), X(1), X(2), X(0))
    b.ret()

    b.label(107); b.func_info("fun_crash_merge_with", 0); b.label(108)
    b.allocate(0, 0)
    b.make_fun3(f_crash3, X(0), []); b.move(lit_m1, X(1)); b.move(lit_m2, X(2))
    b.call_ext(3, "maps", "merge_with")
    b.deallocate(0)
    b.ret()

    b.label(111); b.func_info("fun_crash_intersect_with", 0); b.label(112)
    b.allocate(0, 0)
    b.make_fun3(f_crash3, X(0), []); b.move(lit_m1, X(1)); b.move(lit_m2, X(2))
    b.call_ext(3, "maps", "intersect_with")
    b.deallocate(0)
    b.ret()

    b.label(115); b.func_info("badarg_keymerge_pos0", 0); b.label(116)
    b.move(I(0), X(0)); b.move(lit_km1, X(1)); b.move(lit_km2, X(2))
    b.call_ext_only(3, "lists", "keymerge")

    b.label(119); b.func_info("badarg_keymerge_atompos", 0); b.label(120)
    b.move(A("a"), X(0)); b.move(lit_km1, X(1)); b.move(lit_km2, X(2))
    b.call_ext_only(3, "lists", "keymerge")

    b.label(123); b.func_info("badarg_keymerge_nontuple", 0); b.label(124)
    b.move(I(1), X(0)); b.move(lit_km1, X(1)); b.move(lit_bad_nontup, X(2))
    b.call_ext_only(3, "lists", "keymerge")

    b.label(127); b.func_info("badarg_keymerge_short", 0); b.label(128)
    b.move(I(2), X(0)); b.move(lit_bad_short, X(1)); b.move(lit_km2, X(2))
    b.call_ext_only(3, "lists", "keymerge")

    b.label(131); b.func_info("badarg_ukeymerge_nontuple", 0); b.label(132)
    b.move(I(1), X(0)); b.move(lit_bad_nontup, X(1)); b.move(lit_km2, X(2))
    b.call_ext_only(3, "lists", "ukeymerge")

    b.label(135); b.func_info("unknown_maps_intersect3", 0); b.label(136)
    b.move(lit_empty, X(0)); b.move(lit_empty, X(1)); b.move(lit_empty, X(2))
    b.call_ext_only(3, "maps", "intersect")

    b.label(139); b.func_info("unknown_maps_merge_with2", 0); b.label(140)
    b.move(lit_empty, X(0)); b.move(lit_empty, X(1))
    b.call_ext_only(2, "maps", "merge_with")

    b.label(143); b.func_info("unknown_lists_keymerge2", 0); b.label(144)
    b.move(I(1), X(0)); b.move(NIL(), X(1))
    b.call_ext_only(2, "lists", "keymerge")

    b.label(147); b.func_info("unknown_lists_ukeymerge2", 0); b.label(148)
    b.move(I(1), X(0)); b.move(NIL(), X(1))
    b.call_ext_only(2, "lists", "ukeymerge")

    b.label(151); b.func_info("merge_with_syslimit", 0); b.label(152)
    b.allocate(1, 0)
    b.move(I(1), X(0)); b.move(I(17), X(1)); b.call_ext(2, "lists", "seq")
    b.move(I(1), X(1)); b.call_ext(2, "maps", "from_keys")
    b.move(X(0), Y(0))
    b.move(I(18), X(0)); b.move(I(34), X(1)); b.call_ext(2, "lists", "seq")
    b.move(I(2), X(1)); b.call_ext(2, "maps", "from_keys")
    b.move(X(0), X(2))
    b.move(Y(0), X(1))
    b.make_fun3(f_sum_kv, X(0), [])
    b.call_ext_last(3, "maps", "merge_with", 1)

    # Lambdas
    b.label(170); b.func_info("f_add_bias", 4); b.label(171)
    # X(0)=K, X(1)=V1, X(2)=V2, X(3)=Bias
    b.gc_bif2(250, 4, "erlang", "+", X(1), X(2), X(0))
    b.gc_bif2(250, 4, "erlang", "+", X(0), X(3), X(0))
    b.ret()

    b.label(172); b.func_info("f_sum_kv", 3); b.label(173)
    b.gc_bif2(250, 3, "erlang", "+", X(1), X(2), X(0))
    b.ret()

    b.label(174); b.func_info("f_crash3", 3); b.label(175)
    b.badmatch(A("boom"))

    b.label(176); b.func_info("f_id2", 2); b.label(177)
    b.ret()

    b.label(178); b.func_info("f_grow3", 3); b.label(179)
    b.allocate(3, 3)
    b.move(X(1), Y(0))
    b.move(X(2), Y(1))
    b.move(I(110), X(0))
    b.call(1, 190)  # burn(110) keeps 550 words live -> forces GC + arena growth + shrink
    b.move(X(0), Y(2))
    b.bif1(250, "erlang", "length", Y(2), X(0))
    b.is_eq_exact(250, X(0), I(110))
    b.gc_bif2(250, 0, "erlang", "+", Y(0), Y(1), X(0))
    b.deallocate(3)
    b.ret()

    b.label(180); b.func_info("f_preempt3", 4); b.label(181)
    # X(0)=K, X(1)=V1, X(2)=V2, X(3)=Peer
    b.allocate(2, 4)
    b.move(X(1), Y(0))
    b.move(X(2), Y(1))
    b.test_heap(3, 4)
    b.put_tuple2(X(1), [A("k"), X(0)])
    b.move(X(3), X(0))
    b.send()
    b.move(I(4), X(0))
    b.call(1, 190)
    b.gc_bif2(250, 0, "erlang", "+", Y(0), Y(1), X(0))
    b.deallocate(2)
    b.ret()

    b.label(182); b.func_info("f_check_key", 3); b.label(183)
    b.is_eq_exact(184, X(0), A("b"))
    b.gc_bif2(250, 3, "erlang", "+", X(1), X(2), X(0))
    b.ret()
    b.label(184)
    b.is_eq_exact(250, X(0), A("c"))
    b.gc_bif2(250, 3, "erlang", "+", X(1), X(2), X(0))
    b.ret()

    # burn(N): builds N-element temporary list of 2-tuples to exercise GC & arena growth
    b.label(189); b.func_info("burn", 1); b.label(190)
    b.move(NIL(), X(1))
    b.label(191)
    b.is_eq_exact(192, X(0), I(0))
    b.move(X(1), X(0))
    b.ret()
    b.label(192)
    b.test_heap(5, 2)
    b.put_tuple2(X(2), [X(0), I(1)])
    b.put_list(X(2), X(1), X(1))
    b.gc_bif2(250, 2, "erlang", "-", X(0), I(1), X(0))
    b.jump(191)

    # Shared fail label
    b.label(250)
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
    "w3_litt_stored": build_w3_litt_stored,
    "w3_litt_fixed": build_w3_litt_fixed,
    "w3_litt_dynamic": build_w3_litt_dynamic,
    "w3_features": build_w3_features,
    "w4_features": build_w4_features,
    "w4_arena_grow": build_w4_arena_grow,
    "w5_maps": build_w5_maps,
    "w5_caps": build_w5_caps,
    "w6_maps": build_w6_maps,
    "w7_maps_stdlib": build_w7_maps_stdlib,
    "w9_maps_extra": build_w9_maps_extra,
    "w10_maps_lists": build_w10_maps_lists,
    "w11_lists_extra": build_w11_lists_extra,
    "w12_lists_hof": build_w12_lists_hof,
    "w13_lists_hof2": build_w13_lists_hof2,
    "w14_maps_hof": build_w14_maps_hof,
    "w15_hof_extra": build_w15_hof_extra,
    "w16_lists_more": build_w16_lists_more,
    "w17_lists_util": build_w17_lists_util,
    "w18_lists_maps": build_w18_lists_maps,
    "w19_sort": build_w19_sort,
    "w20_cmp_keysort": build_w20_cmp_keysort,
    "w21_key_mon": build_w21_key_mon,
    "w22_vfs_actors": build_w22_vfs_actors,
    "w23_maps_keymerge": build_w23_maps_keymerge,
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
