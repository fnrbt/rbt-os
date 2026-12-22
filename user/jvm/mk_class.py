#!/usr/bin/env python3
"""Standard JVM 0xCAFEBABE .class file assembler and fixture generator.

Emits valid JVMS §4 class files (constant pool with Utf8, Integer, Long,
Class, String, NameAndType, Fieldref, Methodref; access flags; fields;
methods; Code attributes with max_stack, max_locals, and exception tables)
plus malformed negative fixtures for parser security testing.

Outputs:
  <out_dir>/*.class        - standalone standard JVM .class files
  <out_dir>/jvm_fixtures.h - C header embedding all fixture byte arrays
"""

import os
import struct
import sys

# Constant pool tags (JVMS §4.4)
CP_UTF8 = 1
CP_INTEGER = 3
CP_FLOAT = 4
CP_LONG = 5
CP_DOUBLE = 6
CP_CLASS = 7
CP_STRING = 8
CP_FIELDREF = 9
CP_METHODREF = 10
CP_INTERFACE_METHODREF = 11
CP_NAME_AND_TYPE = 12

# Access flags
ACC_PUBLIC = 0x0001
ACC_PRIVATE = 0x0002
ACC_PROTECTED = 0x0004
ACC_STATIC = 0x0008
ACC_FINAL = 0x0010
ACC_SUPER = 0x0020

# newarray types
T_BOOLEAN = 4
T_BYTE = 8
T_INT = 10

# Opcodes
OP_NOP = 0x00
OP_ACONST_NULL = 0x01
OP_ICONST_M1 = 0x02
OP_ICONST_0 = 0x03
OP_ICONST_1 = 0x04
OP_ICONST_2 = 0x05
OP_ICONST_3 = 0x06
OP_ICONST_4 = 0x07
OP_ICONST_5 = 0x08
OP_LCONST_0 = 0x09
OP_LCONST_1 = 0x0A
OP_BIPUSH = 0x10
OP_SIPUSH = 0x11
OP_LDC = 0x12
OP_LDC_W = 0x13
OP_LDC2_W = 0x14
OP_ILOAD = 0x15
OP_LLOAD = 0x16
OP_ALOAD = 0x19
OP_ILOAD_0 = 0x1A
OP_ILOAD_1 = 0x1B
OP_ILOAD_2 = 0x1C
OP_ILOAD_3 = 0x1D
OP_LLOAD_0 = 0x1E
OP_LLOAD_1 = 0x1F
OP_LLOAD_2 = 0x20
OP_LLOAD_3 = 0x21
OP_ALOAD_0 = 0x2A
OP_ALOAD_1 = 0x2B
OP_ALOAD_2 = 0x2C
OP_ALOAD_3 = 0x2D
OP_IALOAD = 0x2E
OP_AALOAD = 0x32
OP_BALOAD = 0x33
OP_ISTORE = 0x36
OP_LSTORE = 0x37
OP_ASTORE = 0x3A
OP_ISTORE_0 = 0x3B
OP_ISTORE_1 = 0x3C
OP_ISTORE_2 = 0x3D
OP_ISTORE_3 = 0x3E
OP_LSTORE_0 = 0x3F
OP_LSTORE_1 = 0x40
OP_LSTORE_2 = 0x41
OP_LSTORE_3 = 0x42
OP_ASTORE_0 = 0x4B
OP_ASTORE_1 = 0x4C
OP_ASTORE_2 = 0x4D
OP_ASTORE_3 = 0x4E
OP_IASTORE = 0x4F
OP_AASTORE = 0x53
OP_BASTORE = 0x54
OP_POP = 0x57
OP_POP2 = 0x58
OP_DUP = 0x59
OP_DUP2 = 0x5C
OP_SWAP = 0x5F
OP_IADD = 0x60
OP_LADD = 0x61
OP_ISUB = 0x64
OP_LSUB = 0x65
OP_IMUL = 0x68
OP_IDIV = 0x6C
OP_IREM = 0x70
OP_INEG = 0x74
OP_IINC = 0x84
OP_LCMP = 0x94
OP_IFEQ = 0x99
OP_IFNE = 0x9A
OP_IFLT = 0x9B
OP_IFGE = 0x9C
OP_IFGT = 0x9D
OP_IFLE = 0x9E
OP_IF_ICMPEQ = 0x9F
OP_IF_ICMPNE = 0xA0
OP_IF_ICMPLT = 0xA1
OP_IF_ICMPGE = 0xA2
OP_IF_ICMPGT = 0xA3
OP_IF_ICMPLE = 0xA4
OP_GOTO = 0xA7
OP_TABLESWITCH = 0xAA
OP_LOOKUPSWITCH = 0xAB
OP_IRETURN = 0xAC
OP_LRETURN = 0xAD
OP_ARETURN = 0xB0
OP_RETURN = 0xB1
OP_GETSTATIC = 0xB2
OP_PUTSTATIC = 0xB3
OP_GETFIELD = 0xB4
OP_PUTFIELD = 0xB5
OP_INVOKEVIRTUAL = 0xB6
OP_INVOKESPECIAL = 0xB7
OP_INVOKESTATIC = 0xB8
OP_NEW = 0xBB
OP_NEWARRAY = 0xBC
OP_ANEWARRAY = 0xBD
OP_ARRAYLENGTH = 0xBE
OP_ATHROW = 0xBF
OP_CHECKCAST = 0xC0
OP_INSTANCEOF = 0xC1
OP_IFNULL = 0xC6
OP_IFNONNULL = 0xC7


class ClassBuilder:
    def __init__(self, this_name: str, super_name: str = "java/lang/Object",
                 access_flags: int = ACC_PUBLIC | ACC_SUPER,
                 major: int = 52, minor: int = 0):
        self.major = major
        self.minor = minor
        self.access_flags = access_flags
        # Constant pool entries stored as raw bytes; index 0 unused.
        self._cp = [b""]
        self._utf8_map = {}
        self._int_map = {}
        self._long_map = {}
        self._class_map = {}
        self._str_map = {}
        self._nat_map = {}
        self._field_map = {}
        self._method_map = {}

        self.this_class = self.cp_class(this_name)
        self.super_class = self.cp_class(super_name) if super_name else 0
        self.fields = []
        self.methods = []

    def _add_cp(self, payload: bytes, wide: bool = False) -> int:
        idx = len(self._cp)
        self._cp.append(payload)
        if wide:
            self._cp.append(None)  # unusable slot after Long/Double
        return idx

    def cp_utf8(self, text: str) -> int:
        if text in self._utf8_map:
            return self._utf8_map[text]
        data = text.encode("utf-8")
        idx = self._add_cp(struct.pack(">BH", CP_UTF8, len(data)) + data)
        self._utf8_map[text] = idx
        return idx

    def cp_int(self, val: int) -> int:
        val &= 0xFFFFFFFF
        if val >= 0x80000000:
            val -= 0x100000000
        if val in self._int_map:
            return self._int_map[val]
        idx = self._add_cp(struct.pack(">Bi", CP_INTEGER, val))
        self._int_map[val] = idx
        return idx

    def cp_long(self, val: int) -> int:
        val &= 0xFFFFFFFFFFFFFFFF
        if val >= 0x8000000000000000:
            val -= 0x10000000000000000
        if val in self._long_map:
            return self._long_map[val]
        idx = self._add_cp(struct.pack(">Bq", CP_LONG, val), wide=True)
        self._long_map[val] = idx
        return idx

    def cp_class(self, name: str) -> int:
        if name in self._class_map:
            return self._class_map[name]
        nidx = self.cp_utf8(name)
        idx = self._add_cp(struct.pack(">BH", CP_CLASS, nidx))
        self._class_map[name] = idx
        return idx

    def cp_string(self, text: str) -> int:
        if text in self._str_map:
            return self._str_map[text]
        sidx = self.cp_utf8(text)
        idx = self._add_cp(struct.pack(">BH", CP_STRING, sidx))
        self._str_map[text] = idx
        return idx

    def cp_nat(self, name: str, desc: str) -> int:
        key = (name, desc)
        if key in self._nat_map:
            return self._nat_map[key]
        nidx = self.cp_utf8(name)
        didx = self.cp_utf8(desc)
        idx = self._add_cp(struct.pack(">BHH", CP_NAME_AND_TYPE, nidx, didx))
        self._nat_map[key] = idx
        return idx

    def cp_fieldref(self, cls: str, name: str, desc: str) -> int:
        key = (cls, name, desc)
        if key in self._field_map:
            return self._field_map[key]
        cidx = self.cp_class(cls)
        nat = self.cp_nat(name, desc)
        idx = self._add_cp(struct.pack(">BHH", CP_FIELDREF, cidx, nat))
        self._field_map[key] = idx
        return idx

    def cp_methodref(self, cls: str, name: str, desc: str) -> int:
        key = (cls, name, desc)
        if key in self._method_map:
            return self._method_map[key]
        cidx = self.cp_class(cls)
        nat = self.cp_nat(name, desc)
        idx = self._add_cp(struct.pack(">BHH", CP_METHODREF, cidx, nat))
        self._method_map[key] = idx
        return idx

    def add_field(self, access: int, name: str, desc: str) -> None:
        self.fields.append(struct.pack(
            ">HHHH", access, self.cp_utf8(name), self.cp_utf8(desc), 0
        ))

    def add_method(self, access: int, name: str, desc: str,
                   max_stack: int, max_locals: int, code: "CodeBuilder") -> None:
        code_bytes = code.build()
        exc_entries = code.build_exceptions()
        attr_body = (
            struct.pack(">HHI", max_stack, max_locals, len(code_bytes))
            + code_bytes
            + struct.pack(">H", len(exc_entries))
            + b"".join(exc_entries)
            + struct.pack(">H", 0)  # code sub-attributes count
        )
        code_attr = struct.pack(">HI", self.cp_utf8("Code"), len(attr_body)) + attr_body
        self.methods.append(
            struct.pack(">HHHH", access, self.cp_utf8(name), self.cp_utf8(desc), 1)
            + code_attr
        )

    def build(self) -> bytes:
        out = bytearray()
        out += struct.pack(">IHHH", 0xCAFEBABE, self.minor, self.major, len(self._cp))
        for entry in self._cp[1:]:
            if entry is not None:
                out += entry
        out += struct.pack(">HHHH", self.access_flags, self.this_class, self.super_class, 0)
        out += struct.pack(">H", len(self.fields))
        for f in self.fields:
            out += f
        out += struct.pack(">H", len(self.methods))
        for m in self.methods:
            out += m
        out += struct.pack(">H", 0)  # class attributes count
        return bytes(out)


class CodeBuilder:
    def __init__(self, cb: ClassBuilder):
        self.cb = cb
        self.buf = bytearray()
        self.labels = {}
        self.fixups = []  # (op_pos, patch_pos, label_name)
        self.fixups32 = []  # (op_pos, patch_pos, label_name)
        self.exceptions = []  # (start_lbl, end_lbl, handler_lbl, catch_cls_or_None)

    def pc(self) -> int:
        return len(self.buf)

    def label(self, name: str) -> "CodeBuilder":
        self.labels[name] = len(self.buf)
        return self

    def op(self, opcode: int) -> "CodeBuilder":
        self.buf.append(opcode)
        return self

    def u1(self, opcode: int, val: int) -> "CodeBuilder":
        self.buf.append(opcode)
        self.buf.append(val & 0xFF)
        return self

    def s1(self, opcode: int, val: int) -> "CodeBuilder":
        self.buf.append(opcode)
        self.buf += struct.pack(">b", val)
        return self

    def s2(self, opcode: int, val: int) -> "CodeBuilder":
        self.buf.append(opcode)
        self.buf += struct.pack(">h", val)
        return self

    def u2(self, opcode: int, val: int) -> "CodeBuilder":
        self.buf.append(opcode)
        self.buf += struct.pack(">H", val)
        return self

    def iinc(self, idx: int, delta: int) -> "CodeBuilder":
        self.buf.append(OP_IINC)
        self.buf += struct.pack(">Bb", idx, delta)
        return self

    def iconst(self, val: int) -> "CodeBuilder":
        if -1 <= val <= 5:
            return self.op(OP_ICONST_0 + val)
        if -128 <= val <= 127:
            return self.s1(OP_BIPUSH, val)
        if -32768 <= val <= 32767:
            return self.s2(OP_SIPUSH, val)
        return self.ldc_int(val)

    def ldc_int(self, val: int) -> "CodeBuilder":
        idx = self.cb.cp_int(val)
        if idx <= 255:
            return self.u1(OP_LDC, idx)
        return self.u2(OP_LDC_W, idx)

    def ldc_str(self, text: str) -> "CodeBuilder":
        idx = self.cb.cp_string(text)
        if idx <= 255:
            return self.u1(OP_LDC, idx)
        return self.u2(OP_LDC_W, idx)

    def ldc_long(self, val: int) -> "CodeBuilder":
        idx = self.cb.cp_long(val)
        return self.u2(OP_LDC2_W, idx)

    def branch(self, opcode: int, target_label: str) -> "CodeBuilder":
        op_pos = len(self.buf)
        self.buf.append(opcode)
        patch_pos = len(self.buf)
        self.buf += b"\x00\x00"
        self.fixups.append((op_pos, patch_pos, target_label))
        return self

    def new(self, cls: str) -> "CodeBuilder":
        return self.u2(OP_NEW, self.cb.cp_class(cls))

    def anewarray(self, cls: str) -> "CodeBuilder":
        return self.u2(OP_ANEWARRAY, self.cb.cp_class(cls))

    def checkcast(self, cls: str) -> "CodeBuilder":
        return self.u2(OP_CHECKCAST, self.cb.cp_class(cls))

    def instanceof(self, cls: str) -> "CodeBuilder":
        return self.u2(OP_INSTANCEOF, self.cb.cp_class(cls))

    def _emit_switch_pad(self, pad_byte: int = 0) -> None:
        pad = (4 - (len(self.buf) & 3)) & 3
        self.buf += bytes([pad_byte]) * pad

    def tableswitch(self, default_label: str, low: int, case_labels: list[str],
                    pad_byte: int = 0) -> "CodeBuilder":
        op_pos = len(self.buf)
        self.buf.append(OP_TABLESWITCH)
        self._emit_switch_pad(pad_byte)
        def_pos = len(self.buf)
        self.buf += b"\x00\x00\x00\x00"
        self.fixups32.append((op_pos, def_pos, default_label))
        high = low + len(case_labels) - 1
        self.buf += struct.pack(">ii", low, high)
        for lbl in case_labels:
            p = len(self.buf)
            self.buf += b"\x00\x00\x00\x00"
            self.fixups32.append((op_pos, p, lbl))
        return self

    def lookupswitch(self, default_label: str, pairs: list[tuple[int, str]],
                     pad_byte: int = 0) -> "CodeBuilder":
        op_pos = len(self.buf)
        self.buf.append(OP_LOOKUPSWITCH)
        self._emit_switch_pad(pad_byte)
        def_pos = len(self.buf)
        self.buf += b"\x00\x00\x00\x00"
        self.fixups32.append((op_pos, def_pos, default_label))
        self.buf += struct.pack(">i", len(pairs))
        for match, lbl in pairs:
            self.buf += struct.pack(">i", match)
            p = len(self.buf)
            self.buf += b"\x00\x00\x00\x00"
            self.fixups32.append((op_pos, p, lbl))
        return self

    def getfield(self, cls: str, name: str, desc: str) -> "CodeBuilder":
        return self.u2(OP_GETFIELD, self.cb.cp_fieldref(cls, name, desc))

    def putfield(self, cls: str, name: str, desc: str) -> "CodeBuilder":
        return self.u2(OP_PUTFIELD, self.cb.cp_fieldref(cls, name, desc))

    def getstatic(self, cls: str, name: str, desc: str) -> "CodeBuilder":
        return self.u2(OP_GETSTATIC, self.cb.cp_fieldref(cls, name, desc))

    def putstatic(self, cls: str, name: str, desc: str) -> "CodeBuilder":
        return self.u2(OP_PUTSTATIC, self.cb.cp_fieldref(cls, name, desc))

    def invokevirtual(self, cls: str, name: str, desc: str) -> "CodeBuilder":
        return self.u2(OP_INVOKEVIRTUAL, self.cb.cp_methodref(cls, name, desc))

    def invokespecial(self, cls: str, name: str, desc: str) -> "CodeBuilder":
        return self.u2(OP_INVOKESPECIAL, self.cb.cp_methodref(cls, name, desc))

    def invokestatic(self, cls: str, name: str, desc: str) -> "CodeBuilder":
        return self.u2(OP_INVOKESTATIC, self.cb.cp_methodref(cls, name, desc))

    def catch(self, start_lbl: str, end_lbl: str, handler_lbl: str,
              catch_cls: str | None) -> "CodeBuilder":
        cidx = self.cb.cp_class(catch_cls) if catch_cls is not None else 0
        self.exceptions.append((start_lbl, end_lbl, handler_lbl, cidx))
        return self

    def build(self) -> bytes:
        for op_pos, patch_pos, target_label in self.fixups:
            rel = self.labels[target_label] - op_pos
            struct.pack_into(">h", self.buf, patch_pos, rel)
        for op_pos, patch_pos, target_label in self.fixups32:
            rel = self.labels[target_label] - op_pos
            struct.pack_into(">i", self.buf, patch_pos, rel)
        return bytes(self.buf)

    def build_exceptions(self) -> list[bytes]:
        out = []
        for s_lbl, e_lbl, h_lbl, cidx in self.exceptions:
            out.append(struct.pack(
                ">HHHH",
                self.labels[s_lbl],
                self.labels[e_lbl],
                self.labels[h_lbl],
                cidx,
            ))
        return out


# ---------------------------------------------------------------------------
# Test fixtures
# ---------------------------------------------------------------------------

def build_base() -> bytes:
    cb = ClassBuilder("Base")
    cb.add_field(ACC_PUBLIC, "x", "I")

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V")
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).putfield("Base", "x", "I")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "(I)V", 2, 2, c)

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).getfield("Base", "x", "I").op(OP_ILOAD_1).op(OP_IADD).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "compute", "(I)I", 2, 2, c)
    return cb.build()


def build_derived() -> bytes:
    cb = ClassBuilder("Derived", super_name="Base")
    cb.add_field(ACC_PUBLIC, "y", "I")

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).invokespecial("Base", "<init>", "(I)V")
    c.op(OP_ALOAD_0).op(OP_ILOAD_2).putfield("Derived", "y", "I")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "(II)V", 2, 3, c)

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).getfield("Base", "x", "I").iconst(10).op(OP_IMUL)
    c.op(OP_ALOAD_0).getfield("Derived", "y", "I").op(OP_IADD)
    c.op(OP_ILOAD_1).op(OP_IADD).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "compute", "(I)I", 3, 2, c)
    return cb.build()


def build_object_test() -> bytes:
    cb = ClassBuilder("ObjectTest")
    cb.add_field(ACC_PUBLIC | ACC_STATIC, "counter", "I")

    # run()I -> Base(5).compute(2) [7] + Derived(3,7).compute(2) [39] = 46
    # Plus mutates Derived.x to 4 -> compute(0) = 47; stores counter=47; returns 7+39+47 = 93
    c = CodeBuilder(cb)
    c.new("Base").op(OP_DUP).iconst(5).invokespecial("Base", "<init>", "(I)V").op(OP_ASTORE_0)
    c.new("Derived").op(OP_DUP).iconst(3).iconst(7).invokespecial("Derived", "<init>", "(II)V").op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).iconst(2).invokevirtual("Base", "compute", "(I)I")
    c.op(OP_ALOAD_1).iconst(2).invokevirtual("Base", "compute", "(I)I")
    c.op(OP_IADD)
    c.op(OP_ALOAD_1).iconst(4).putfield("Base", "x", "I")
    c.op(OP_ALOAD_1).iconst(0).invokevirtual("Base", "compute", "(I)I")
    c.op(OP_DUP).putstatic("ObjectTest", "counter", "I")
    c.op(OP_IADD)
    c.op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "run", "()I", 4, 2, c)

    # getStaticCounter()I
    c = CodeBuilder(cb)
    c.getstatic("ObjectTest", "counter", "I").op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "getStaticCounter", "()I", 1, 0, c)

    # nullGetField()I -> catches NullPointerException and returns 1
    c = CodeBuilder(cb)
    c.label("try_s")
    c.op(OP_ACONST_NULL).getfield("Base", "x", "I").op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/NullPointerException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "nullGetField", "()I", 2, 1, c)

    # nullPutFieldUncaught()V
    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).iconst(9).putfield("Base", "x", "I").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "nullPutFieldUncaught", "()V", 2, 0, c)
    return cb.build()


def build_array_test() -> bytes:
    cb = ClassBuilder("ArrayTest")

    # sumSquares()I -> int[5], a[i]=i*i, returns sum(30) + len(5)*10 = 80
    c = CodeBuilder(cb)
    c.iconst(5).u1(OP_NEWARRAY, T_INT).op(OP_ASTORE_0)
    c.iconst(0).op(OP_ISTORE_1)  # i
    c.label("loop1")
    c.op(OP_ILOAD_1).op(OP_ALOAD_0).op(OP_ARRAYLENGTH).branch(OP_IF_ICMPGE, "done1")
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).op(OP_ILOAD_1).op(OP_ILOAD_1).op(OP_IMUL).op(OP_IASTORE)
    c.iinc(1, 1).branch(OP_GOTO, "loop1")
    c.label("done1")
    c.iconst(0).op(OP_ISTORE_2)  # sum
    c.iconst(0).op(OP_ISTORE_1)  # i
    c.label("loop2")
    c.op(OP_ILOAD_1).op(OP_ALOAD_0).op(OP_ARRAYLENGTH).branch(OP_IF_ICMPGE, "done2")
    c.op(OP_ILOAD_2).op(OP_ALOAD_0).op(OP_ILOAD_1).op(OP_IALOAD).op(OP_IADD).op(OP_ISTORE_2)
    c.iinc(1, 1).branch(OP_GOTO, "loop2")
    c.label("done2")
    c.op(OP_ILOAD_2).op(OP_ALOAD_0).op(OP_ARRAYLENGTH).iconst(10).op(OP_IMUL).op(OP_IADD)
    c.op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sumSquares", "()I", 4, 3, c)

    # byteSignExtend()I -> stores -5 into byte[4][2], reads back (-5)
    c = CodeBuilder(cb)
    c.iconst(4).u1(OP_NEWARRAY, T_BYTE).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(2).iconst(-5).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(2).op(OP_BALOAD).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "byteSignExtend", "()I", 3, 1, c)

    # oobCaught(I)I -> creates int[3], accesses a[idx]; returns 100 on ArrayIndexOutOfBoundsException
    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_INT).op(OP_ASTORE_1)
    c.label("try_s")
    c.op(OP_ALOAD_1).op(OP_ILOAD_0).op(OP_IALOAD).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(100).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/ArrayIndexOutOfBoundsException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "oobCaught", "(I)I", 2, 2, c)

    # negArraySizeCaught()I -> returns 1 if NegativeArraySizeException caught
    c = CodeBuilder(cb)
    c.label("try_s")
    c.iconst(-1).u1(OP_NEWARRAY, T_INT).op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/NegativeArraySizeException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "negArraySizeCaught", "()I", 2, 1, c)

    # nullArrayLengthCaught()I -> returns 1 if NullPointerException caught
    c = CodeBuilder(cb)
    c.label("try_s")
    c.op(OP_ACONST_NULL).op(OP_ARRAYLENGTH).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/NullPointerException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "nullArrayLengthCaught", "()I", 2, 1, c)
    return cb.build()


def build_control_test() -> bytes:
    cb = ClassBuilder("ControlTest")

    # fib(I)I
    c = CodeBuilder(cb)
    c.op(OP_ILOAD_0).iconst(1).branch(OP_IF_ICMPGT, "rec")
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    c.label("rec")
    c.op(OP_ILOAD_0).iconst(1).op(OP_ISUB).invokestatic("ControlTest", "fib", "(I)I")
    c.op(OP_ILOAD_0).iconst(2).op(OP_ISUB).invokestatic("ControlTest", "fib", "(I)I")
    c.op(OP_IADD).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "fib", "(I)I", 4, 1, c)

    # fact(I)I
    c = CodeBuilder(cb)
    c.op(OP_ILOAD_0).iconst(1).branch(OP_IF_ICMPGT, "rec")
    c.iconst(1).op(OP_IRETURN)
    c.label("rec")
    c.op(OP_ILOAD_0)
    c.op(OP_ILOAD_0).iconst(1).op(OP_ISUB).invokestatic("ControlTest", "fact", "(I)I")
    c.op(OP_IMUL).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "fact", "(I)I", 4, 1, c)

    # loopSum(I)I -> sum 1..n
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)  # sum
    c.iconst(1).op(OP_ISTORE_2)  # i
    c.label("loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "done")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1).branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "loopSum", "(I)I", 2, 3, c)

    # divSafe(II)I
    c = CodeBuilder(cb)
    c.op(OP_ILOAD_0).op(OP_ILOAD_1).op(OP_IDIV).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "divSafe", "(II)I", 2, 2, c)

    # remSafe(II)I
    c = CodeBuilder(cb)
    c.op(OP_ILOAD_0).op(OP_ILOAD_1).op(OP_IREM).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "remSafe", "(II)I", 2, 2, c)

    # divZeroCaught()I -> returns 1 if ArithmeticException caught
    c = CodeBuilder(cb)
    c.label("try_s")
    c.iconst(10).iconst(0).op(OP_IDIV).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/ArithmeticException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "divZeroCaught", "()I", 2, 1, c)

    # branches()I -> exercises ineg, ifeq, ifne, iflt, ifge, ifgt, ifle, ifnull, ifnonnull
    c = CodeBuilder(cb)
    c.iconst(5).op(OP_INEG).branch(OP_IFLT, "b1").iconst(0).op(OP_IRETURN)
    c.label("b1").iconst(0).branch(OP_IFEQ, "b2").iconst(0).op(OP_IRETURN)
    c.label("b2").iconst(1).branch(OP_IFNE, "b3").iconst(0).op(OP_IRETURN)
    c.label("b3").iconst(0).branch(OP_IFGE, "b4").iconst(0).op(OP_IRETURN)
    c.label("b4").iconst(1).branch(OP_IFGT, "b5").iconst(0).op(OP_IRETURN)
    c.label("b5").iconst(0).branch(OP_IFLE, "b6").iconst(0).op(OP_IRETURN)
    c.label("b6").op(OP_ACONST_NULL).branch(OP_IFNULL, "b7").iconst(0).op(OP_IRETURN)
    c.label("b7").new("Base").branch(OP_IFNONNULL, "ok").iconst(0).op(OP_IRETURN)
    c.label("ok").iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "branches", "()I", 2, 0, c)

    # infiniteLoop()V -> exercises step budget
    c = CodeBuilder(cb)
    c.label("spin").op(OP_NOP).branch(OP_GOTO, "spin")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "infiniteLoop", "()V", 1, 0, c)
    return cb.build()


def build_my_app_exception() -> bytes:
    cb = ClassBuilder("MyAppException", super_name="java/lang/Exception")
    cb.add_field(ACC_PUBLIC, "code", "I")
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Exception", "<init>", "()V")
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).putfield("MyAppException", "code", "I")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "(I)V", 2, 2, c)
    return cb.build()


def build_exception_test() -> bytes:
    cb = ClassBuilder("ExceptionTest")

    # innerThrow(I)V -> throws new MyAppException(code)
    c = CodeBuilder(cb)
    c.new("MyAppException").op(OP_DUP).op(OP_ILOAD_0)
    c.invokespecial("MyAppException", "<init>", "(I)V")
    c.op(OP_ATHROW)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "innerThrow", "(I)V", 3, 1, c)

    # middle(I)I -> only catches ArithmeticException (must NOT catch MyAppException)
    c = CodeBuilder(cb)
    c.label("try_s")
    c.op(OP_ILOAD_0).invokestatic("ExceptionTest", "innerThrow", "(I)V")
    c.iconst(0).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(-999).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/ArithmeticException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "middle", "(I)I", 2, 1, c)

    # outerCatch(I)I -> catches MyAppException across middle() and returns e.code
    c = CodeBuilder(cb)
    c.label("try_s")
    c.op(OP_ILOAD_0).invokestatic("ExceptionTest", "middle", "(I)I").op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.getfield("MyAppException", "code", "I").op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "MyAppException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "outerCatch", "(I)I", 2, 1, c)

    # catchAll()I -> catch_type == 0 catches ArithmeticException
    c = CodeBuilder(cb)
    c.label("try_s")
    c.iconst(1).iconst(0).op(OP_IDIV).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(77).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", None)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "catchAll", "()I", 2, 1, c)

    # directThrowCaught()I -> throws RuntimeException, caught by handler
    c = CodeBuilder(cb)
    c.label("try_s")
    c.new("java/lang/RuntimeException").op(OP_DUP)
    c.invokespecial("java/lang/RuntimeException", "<init>", "()V")
    c.op(OP_ATHROW)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(55).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/RuntimeException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "directThrowCaught", "()I", 3, 1, c)

    # uncaught()V -> propagates MyAppException out of top-level frame
    c = CodeBuilder(cb)
    c.iconst(42).invokestatic("ExceptionTest", "middle", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "uncaught", "()V", 2, 0, c)
    return cb.build()


def build_cap_test() -> bytes:
    cb = ClassBuilder("CapTest")

    # callClock()J
    c = CodeBuilder(cb)
    c.invokestatic("rbt/cap/Clock", "nowNs", "()J").op(OP_LRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "callClock", "()J", 2, 0, c)

    # callRandom()I -> fills byte[16], returns count * 1000 + (b[0] & 0x7F)
    c = CodeBuilder(cb)
    c.iconst(16).u1(OP_NEWARRAY, T_BYTE).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("rbt/cap/Random", "nextBytes", "([B)I")
    c.op(OP_ISTORE_1)
    c.op(OP_ILOAD_1).iconst(1000).op(OP_IMUL)
    c.op(OP_ALOAD_0).iconst(0).op(OP_BALOAD)
    c.op(OP_IADD).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "callRandom", "()I", 4, 2, c)

    # callPkgOpen()J -> openAsset(0x0123456789ABCDEF, 0xFEDCBA9876543210)
    c = CodeBuilder(cb)
    c.ldc_long(0x0123456789ABCDEF)
    c.ldc_long(0xFEDCBA9876543210)
    c.invokestatic("rbt/cap/Pkg", "openAsset", "(JJ)J")
    c.op(OP_LRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "callPkgOpen", "()J", 4, 0, c)

    # callPkgSize()J -> lastAssetSize()
    c = CodeBuilder(cb)
    c.invokestatic("rbt/cap/Pkg", "lastAssetSize", "()J").op(OP_LRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "callPkgSize", "()J", 2, 0, c)

    # deniedFileInit()I -> catches SecurityException from java/io/File.<init>
    c = CodeBuilder(cb)
    c.label("try_s")
    c.new("java/io/File").op(OP_DUP).ldc_str("/etc/passwd")
    c.invokespecial("java/io/File", "<init>", "(Ljava/lang/String;)V")
    c.op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/SecurityException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "deniedFileInit", "()I", 4, 1, c)

    # deniedFileInitDirect()I -> invokespecial java/io/File.<init> directly
    c = CodeBuilder(cb)
    c.label("try_s")
    c.op(OP_ACONST_NULL).ldc_str("/etc/shadow")
    c.invokespecial("java/io/File", "<init>", "(Ljava/lang/String;)V")
    c.iconst(0).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/SecurityException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "deniedFileInitDirect", "()I", 3, 1, c)

    # deniedRuntimeExec()I -> catches SecurityException from java/lang/Runtime.exec
    c = CodeBuilder(cb)
    c.label("try_s")
    c.ldc_str("sh").invokestatic("java/lang/Runtime", "exec", "(Ljava/lang/String;)I")
    c.op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/SecurityException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "deniedRuntimeExec", "()I", 2, 1, c)

    # deniedSocket()I -> catches SecurityException from new java/net/Socket
    c = CodeBuilder(cb)
    c.label("try_s")
    c.new("java/net/Socket").op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("try_e")
    c.label("handler")
    c.op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("try_s", "try_e", "handler", "java/lang/SecurityException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "deniedSocket", "()I", 2, 1, c)

    # deniedFileUncaught()V
    c = CodeBuilder(cb)
    c.new("java/io/File").op(OP_DUP).ldc_str("/etc/passwd")
    c.invokespecial("java/io/File", "<init>", "(Ljava/lang/String;)V")
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "deniedFileUncaught", "()V", 3, 0, c)

    # deniedRuntimeExecUncaught()V
    c = CodeBuilder(cb)
    c.ldc_str("/bin/sh").invokestatic("java/lang/Runtime", "exec", "(Ljava/lang/String;)I")
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "deniedRuntimeExecUncaught", "()V", 2, 0, c)
    return cb.build()


def build_wave2_test() -> bytes:
    cb = ClassBuilder("Wave2Test")

    # refArrayBasics()I -> Base[4]: [0]=Base(10), [1]=Derived(2,5), [2]=null, [3]=Base(3)
    # returns 10 + 25 + 4 + 1(null check) + 4(len) = 44
    c = CodeBuilder(cb)
    c.iconst(4).anewarray("Base").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0)
    c.new("Base").op(OP_DUP).iconst(10).invokespecial("Base", "<init>", "(I)V")
    c.op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(1)
    c.new("Derived").op(OP_DUP).iconst(2).iconst(5).invokespecial("Derived", "<init>", "(II)V")
    c.op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(2).op(OP_ACONST_NULL).op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(3)
    c.new("Base").op(OP_DUP).iconst(3).invokespecial("Base", "<init>", "(I)V")
    c.op(OP_AASTORE)
    # sum = [0].compute(0) + [1].compute(0) + [3].compute(1)
    c.op(OP_ALOAD_0).iconst(0).op(OP_AALOAD).iconst(0).invokevirtual("Base", "compute", "(I)I")
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(0).invokevirtual("Base", "compute", "(I)I").op(OP_IADD)
    c.op(OP_ALOAD_0).iconst(3).op(OP_AALOAD).iconst(1).invokevirtual("Base", "compute", "(I)I").op(OP_IADD)
    c.op(OP_ALOAD_0).iconst(2).op(OP_AALOAD).branch(OP_IFNULL, "is_null")
    c.iconst(0).branch(OP_GOTO, "add_len")
    c.label("is_null").iconst(1)
    c.label("add_len").op(OP_IADD)
    c.op(OP_ALOAD_0).op(OP_ARRAYLENGTH).op(OP_IADD)
    c.op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "refArrayBasics", "()I", 6, 1, c)

    # refArrayNullAndOob()I -> bitmask 31
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    # bit 1: aaload on null -> NPE
    c.label("t1_s").op(OP_ACONST_NULL).iconst(0).op(OP_AALOAD).op(OP_POP).branch(OP_GOTO, "t2_s")
    c.label("t1_e").label("t1_h").op(OP_POP).op(OP_ILOAD_0).iconst(1).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("t1_s", "t1_e", "t1_h", "java/lang/NullPointerException")
    # bit 2: aastore on null -> NPE
    c.label("t2_s").op(OP_ACONST_NULL).iconst(0).op(OP_ACONST_NULL).op(OP_AASTORE).branch(OP_GOTO, "t3_s")
    c.label("t2_e").label("t2_h").op(OP_POP).op(OP_ILOAD_0).iconst(2).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("t2_s", "t2_e", "t2_h", "java/lang/NullPointerException")
    # bit 4: aaload idx 2 on Base[2] -> AIOOBE
    c.iconst(2).anewarray("Base").op(OP_ASTORE_1)
    c.label("t3_s").op(OP_ALOAD_1).iconst(2).op(OP_AALOAD).op(OP_POP).branch(OP_GOTO, "t4_s")
    c.label("t3_e").label("t3_h").op(OP_POP).op(OP_ILOAD_0).iconst(4).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("t3_s", "t3_e", "t3_h", "java/lang/ArrayIndexOutOfBoundsException")
    # bit 8: aastore idx -1 on Base[2] -> AIOOBE
    c.label("t4_s").op(OP_ALOAD_1).iconst(-1).op(OP_ACONST_NULL).op(OP_AASTORE).branch(OP_GOTO, "t5_s")
    c.label("t4_e").label("t4_h").op(OP_POP).op(OP_ILOAD_0).iconst(8).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("t4_s", "t4_e", "t4_h", "java/lang/ArrayIndexOutOfBoundsException")
    # bit 16: anewarray size -1 -> NegativeArraySizeException
    c.label("t5_s").iconst(-1).anewarray("Base").op(OP_POP).branch(OP_GOTO, "done")
    c.label("t5_e").label("t5_h").op(OP_POP).op(OP_ILOAD_0).iconst(16).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("t5_s", "t5_e", "t5_h", "java/lang/NegativeArraySizeException")
    c.label("done").op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "refArrayNullAndOob", "()I", 4, 2, c)

    # refArrayStoreCheck()I -> bitmask 31
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    # bit 1: Derived[2] storing Base -> ArrayStoreException
    c.iconst(2).anewarray("Derived").op(OP_ASTORE_1)
    c.label("s1_s").op(OP_ALOAD_1).iconst(0).new("Base").op(OP_DUP).iconst(1).invokespecial("Base", "<init>", "(I)V").op(OP_AASTORE).branch(OP_GOTO, "s2_s")
    c.label("s1_e").label("s1_h").op(OP_POP).op(OP_ILOAD_0).iconst(1).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("s1_s", "s1_e", "s1_h", "java/lang/ArrayStoreException")
    # bit 2: Base[2] storing String -> ArrayStoreException
    c.iconst(2).anewarray("Base").op(OP_ASTORE_1)
    c.label("s2_s").op(OP_ALOAD_1).iconst(0).ldc_str("nope").op(OP_AASTORE).branch(OP_GOTO, "s3")
    c.label("s2_e").label("s2_h").op(OP_POP).op(OP_ILOAD_0).iconst(2).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("s2_s", "s2_e", "s2_h", "java/lang/ArrayStoreException")
    # bit 4: int[2][] storing int[3] succeeds
    c.label("s3").iconst(2).anewarray("[I").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(0).iconst(3).u1(OP_NEWARRAY, T_INT).op(OP_AASTORE)
    c.op(OP_ILOAD_0).iconst(4).op(OP_IADD).op(OP_ISTORE_0)
    # bit 8: int[2][] storing byte[3] -> ArrayStoreException
    c.label("s4_s").op(OP_ALOAD_1).iconst(1).iconst(3).u1(OP_NEWARRAY, T_BYTE).op(OP_AASTORE).branch(OP_GOTO, "s5")
    c.label("s4_e").label("s4_h").op(OP_POP).op(OP_ILOAD_0).iconst(8).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("s4_s", "s4_e", "s4_h", "java/lang/ArrayStoreException")
    # bit 16: Object[3] storing int[2], Base, String succeeds
    c.label("s5").iconst(3).anewarray("java/lang/Object").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(0).iconst(2).u1(OP_NEWARRAY, T_INT).op(OP_AASTORE)
    c.op(OP_ALOAD_1).iconst(1).new("Base").op(OP_DUP).iconst(7).invokespecial("Base", "<init>", "(I)V").op(OP_AASTORE)
    c.op(OP_ALOAD_1).iconst(2).ldc_str("ok").op(OP_AASTORE)
    c.op(OP_ILOAD_0).iconst(16).op(OP_IADD).op(OP_ISTORE_0)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "refArrayStoreCheck", "()I", 6, 2, c)

    # castAndInstanceof()I -> returns 1 if all 18 instanceof/checkcast checks pass
    c = CodeBuilder(cb)
    c.new("Derived").op(OP_DUP).iconst(3).iconst(4).invokespecial("Derived", "<init>", "(II)V").op(OP_ASTORE_0)
    c.new("Base").op(OP_DUP).iconst(9).invokespecial("Base", "<init>", "(I)V").op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).instanceof("Derived").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("Base").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("java/lang/Object").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("java/lang/String").branch(OP_IFNE, "fail")
    c.op(OP_ACONST_NULL).instanceof("Base").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_1).instanceof("Base").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_1).instanceof("Derived").branch(OP_IFNE, "fail")
    # (Base) derived -> compute(0) == 34
    c.op(OP_ALOAD_0).checkcast("Base").iconst(0).invokevirtual("Base", "compute", "(I)I")
    c.iconst(34).branch(OP_IF_ICMPNE, "fail")
    # (Derived) null passes
    c.op(OP_ACONST_NULL).checkcast("Derived").branch(OP_IFNONNULL, "fail")
    # (Derived) base throws ClassCastException
    c.label("cc_s").op(OP_ALOAD_1).checkcast("Derived").op(OP_POP).branch(OP_GOTO, "fail")
    c.label("cc_e").label("cc_h").op(OP_POP)
    c.catch("cc_s", "cc_e", "cc_h", "java/lang/ClassCastException")
    # array covariance & primitive distinction
    c.iconst(2).anewarray("Derived").instanceof("[LBase;").branch(OP_IFEQ, "fail")
    c.iconst(2).anewarray("Base").instanceof("[LDerived;").branch(OP_IFNE, "fail")
    c.iconst(2).u1(OP_NEWARRAY, T_INT).instanceof("[I").branch(OP_IFEQ, "fail")
    c.iconst(2).u1(OP_NEWARRAY, T_INT).instanceof("[B").branch(OP_IFNE, "fail")
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).instanceof("[Z").branch(OP_IFEQ, "fail")
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).instanceof("[B").branch(OP_IFNE, "fail")
    c.iconst(1).anewarray("[I").instanceof("[Ljava/lang/Object;").branch(OP_IFEQ, "fail")
    c.iconst(1).anewarray("[LDerived;").instanceof("[Ljava/lang/Object;").branch(OP_IFEQ, "fail")
    # String instanceof String & Object
    c.ldc_str("abc").instanceof("java/lang/String").branch(OP_IFEQ, "fail")
    c.ldc_str("abc").instanceof("java/lang/Object").branch(OP_IFEQ, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "castAndInstanceof", "()I", 5, 2, c)

    # checkcastUncaught()V -> throws ClassCastException
    c = CodeBuilder(cb)
    c.new("Base").op(OP_DUP).iconst(1).invokespecial("Base", "<init>", "(I)V")
    c.checkcast("Derived").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "checkcastUncaught", "()V", 3, 0, c)

    # tableSwitchTest(I)I -> low=-2..2
    c = CodeBuilder(cb)
    c.op(OP_ILOAD_0)
    c.tableswitch("def", -2, ["c_m2", "c_m1", "c_0", "c_1", "c_2"])
    c.label("c_m2").iconst(200).op(OP_IRETURN)
    c.label("c_m1").iconst(100).op(OP_IRETURN)
    c.label("c_0").iconst(10).op(OP_IRETURN)
    c.label("c_1").iconst(20).op(OP_IRETURN)
    c.label("c_2").iconst(30).op(OP_IRETURN)
    c.label("def").iconst(-1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "tableSwitchTest", "(I)I", 1, 1, c)

    # tableSwitchAligned(I)I -> adds 1, 2, or 3 NOPs to test non-trivial padding
    c = CodeBuilder(cb)
    c.op(OP_NOP).op(OP_NOP).op(OP_ILOAD_0)
    c.tableswitch("def", -1, ["c_m1", "c_0", "c_1"])
    c.label("c_m1").iconst(111).op(OP_IRETURN)
    c.label("c_0").iconst(222).op(OP_IRETURN)
    c.label("c_1").iconst(333).op(OP_IRETURN)
    c.label("def").iconst(-7).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "tableSwitchAligned", "(I)I", 1, 1, c)

    # lookupSwitchTest(I)I -> sparse keys incl INT32_MIN
    c = CodeBuilder(cb)
    c.op(OP_ILOAD_0)
    c.lookupswitch("def", [
        (-2147483648, "k_min"),
        (-100, "k_neg"),
        (0, "k_zero"),
        (42, "k_42"),
        (100000, "k_big"),
    ])
    c.label("k_min").iconst(999).op(OP_IRETURN)
    c.label("k_neg").iconst(11).op(OP_IRETURN)
    c.label("k_zero").iconst(22).op(OP_IRETURN)
    c.label("k_42").iconst(33).op(OP_IRETURN)
    c.label("k_big").iconst(44).op(OP_IRETURN)
    c.label("def").iconst(-9).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "lookupSwitchTest", "(I)I", 1, 1, c)

    # swapDup2Test()I ->
    #   swap: 10, 3 -> swap -> 3 - 10 = -7
    #   dup2(cat1): 10, 3 -> dup2 -> (10-3) + (10-3) = 14
    #   dup2(cat2): 1000L -> dup2 -> ladd == 2000L -> lcmp == 0 -> +100
    # returns -7 + 14 + 100 = 107
    c = CodeBuilder(cb)
    c.iconst(10).iconst(3).op(OP_SWAP).op(OP_ISUB).op(OP_ISTORE_0)
    c.iconst(10).iconst(3).op(OP_DUP2).op(OP_ISUB).op(OP_ISTORE_1).op(OP_ISUB).op(OP_ILOAD_1).op(OP_IADD).op(OP_ILOAD_0).op(OP_IADD).op(OP_ISTORE_0)
    c.ldc_long(1000).op(OP_DUP2).op(OP_LADD).ldc_long(2000).op(OP_LCMP).branch(OP_IFNE, "bad")
    c.op(OP_ILOAD_0).iconst(100).op(OP_IADD).op(OP_IRETURN)
    c.label("bad").iconst(-999).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "swapDup2Test", "()I", 6, 2, c)

    # gcStressLoop(II)I -> allocates int[arr_len] repeatedly, dropping previous ref
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_2)  # checksum
    c.iconst(0).op(OP_ISTORE_3)  # i
    c.label("loop")
    c.op(OP_ILOAD_3).op(OP_ILOAD_0).branch(OP_IF_ICMPGE, "done")
    c.op(OP_ILOAD_1).u1(OP_NEWARRAY, T_INT).u1(OP_ASTORE, 4)
    c.u1(OP_ALOAD, 4).iconst(0).op(OP_ILOAD_3).op(OP_IASTORE)
    c.u1(OP_ALOAD, 4).op(OP_ILOAD_1).iconst(1).op(OP_ISUB).op(OP_ILOAD_3).iconst(2).op(OP_IMUL).op(OP_IASTORE)
    c.op(OP_ILOAD_2)
    c.u1(OP_ALOAD, 4).iconst(0).op(OP_IALOAD).op(OP_IADD)
    c.u1(OP_ALOAD, 4).op(OP_ILOAD_1).iconst(1).op(OP_ISUB).op(OP_IALOAD).op(OP_IADD)
    c.op(OP_ISTORE_2)
    c.iinc(3, 1).branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_2).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "gcStressLoop", "(II)I", 6, 5, c)

    # gcMixedFragStress(I)I -> creates variable-sized live + dead payloads causing
    # middle-of-arena holes to test free-list splitting & coalescing.
    # Keeps Object[4] anchor alive; on each iter allocates int[64], byte[33], Base(i),
    # Derived(i, i+1), stores transient in anchor[i % 4] and reads back previous slot.
    c = CodeBuilder(cb)
    c.iconst(4).anewarray("java/lang/Object").op(OP_ASTORE_1)
    c.iconst(0).op(OP_ISTORE_2)  # acc
    c.iconst(0).op(OP_ISTORE_3)  # i
    c.label("loop")
    c.op(OP_ILOAD_3).op(OP_ILOAD_0).branch(OP_IF_ICMPGE, "done")
    # transient garbage allocations of mixed sizes
    c.s1(OP_BIPUSH, 64).u1(OP_NEWARRAY, T_INT).op(OP_POP)
    c.s1(OP_BIPUSH, 33).u1(OP_NEWARRAY, T_BYTE).op(OP_POP)
    c.new("Derived").op(OP_DUP).op(OP_ILOAD_3).op(OP_ILOAD_3).iconst(1).op(OP_IADD)
    c.invokespecial("Derived", "<init>", "(II)V").u1(OP_ASTORE, 4)
    # idx = i % 4 -> store in anchor[idx]
    c.op(OP_ALOAD_1).op(OP_ILOAD_3).iconst(4).op(OP_IREM).u1(OP_ALOAD, 4).op(OP_AASTORE)
    # allocate another int[48] so Derived isn't at tail
    c.s1(OP_BIPUSH, 48).u1(OP_NEWARRAY, T_INT).op(OP_POP)
    # read anchor[0] if non-null and add x field
    c.op(OP_ALOAD_1).iconst(0).op(OP_AALOAD).checkcast("Base").getfield("Base", "x", "I")
    c.op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_2)
    c.iinc(3, 1).branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_2).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "gcMixedFragStress", "(I)I", 6, 5, c)

    # anewarrayDeniedAmbient()I
    c = CodeBuilder(cb)
    c.label("ts").iconst(2).anewarray("java/io/File").op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("te").label("th").op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("ts", "te", "th", "java/lang/SecurityException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "anewarrayDeniedAmbient", "()I", 2, 1, c)

    # anewarrayDeniedAmbientNested()I
    c = CodeBuilder(cb)
    c.label("ts").iconst(2).anewarray("[Ljava/net/Socket;").op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("te").label("th").op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("ts", "te", "th", "java/lang/SecurityException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "anewarrayDeniedAmbientNested", "()I", 2, 1, c)
    return cb.build()


def build_wave2_malformed_ops() -> bytes:
    """Valid .class container holding intentionally malformed switch/anewarray bytecode."""
    cb = ClassBuilder("Wave2BadOps")

    # 1. tableswitch with non-zero padding byte (0x55)
    c = CodeBuilder(cb)
    c.iconst(0).tableswitch("def", 0, ["def"], pad_byte=0x55)
    c.label("def").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "tableSwitchBadPad", "()V", 2, 0, c)

    # 2. tableswitch with low > high
    c = CodeBuilder(cb)
    c.iconst(0)
    c.op(OP_TABLESWITCH)
    c._emit_switch_pad(0)
    c.buf += struct.pack(">iii", 16, 10, 5)  # low=10 > high=5
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "tableSwitchBadRange", "()V", 2, 0, c)

    # 3. tableswitch with overflowing range (INT32_MIN .. INT32_MAX)
    c = CodeBuilder(cb)
    c.iconst(0)
    c.op(OP_TABLESWITCH)
    c._emit_switch_pad(0)
    c.buf += struct.pack(">iii", 16, -2147483648, 2147483647)
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "tableSwitchOverflowRange", "()V", 2, 0, c)

    # 4. tableswitch with out-of-bounds default jump target
    c = CodeBuilder(cb)
    c.iconst(0)
    c.op(OP_TABLESWITCH)
    c._emit_switch_pad(0)
    c.buf += struct.pack(">iiii", 9999, 0, 0, 20)
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "tableSwitchBadTarget", "()V", 2, 0, c)

    # 5. lookupswitch with negative npairs
    c = CodeBuilder(cb)
    c.iconst(0)
    c.op(OP_LOOKUPSWITCH)
    c._emit_switch_pad(0)
    c.buf += struct.pack(">ii", 12, -1)
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "lookupSwitchNegPairs", "()V", 2, 0, c)

    # 6. lookupswitch with unsorted/duplicate match keys
    c = CodeBuilder(cb)
    c.iconst(5).lookupswitch("def", [(10, "def"), (5, "def")])
    c.label("def").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "lookupSwitchUnsorted", "()V", 2, 0, c)

    # 7. lookupswitch with out-of-bounds jump target
    c = CodeBuilder(cb)
    c.iconst(1)
    c.op(OP_LOOKUPSWITCH)
    c._emit_switch_pad(0)
    c.buf += struct.pack(">iiii", 20, 1, 1, 9999)
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "lookupSwitchBadTarget", "()V", 2, 0, c)

    # 8. lookupswitch with non-zero padding byte
    c = CodeBuilder(cb)
    c.iconst(0).lookupswitch("def", [(0, "def")], pad_byte=0x01)
    c.label("def").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "lookupSwitchBadPad", "()V", 2, 0, c)

    # 9. anewarray with malformed array descriptor "[Q"
    c = CodeBuilder(cb)
    c.iconst(1).anewarray("[Q").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "anewarrayBadDesc", "()V", 2, 0, c)

    # 10. anewarray with bare primitive type "I"
    c = CodeBuilder(cb)
    c.iconst(1).anewarray("I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "anewarrayPrimitive", "()V", 2, 0, c)

    # 11. anewarray with unknown class "NoSuchClass"
    c = CodeBuilder(cb)
    c.iconst(1).anewarray("NoSuchClass").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "anewarrayUnknown", "()V", 2, 0, c)

    return cb.build()


def build_malformed_fixtures() -> dict[str, bytes]:
    valid = build_base()
    # 1. Bad magic
    bad_magic = b"\xDE\xAD\xBE\xEF" + valid[4:]
    # 2. Bad major version (99)
    bad_ver = valid[:6] + struct.pack(">H", 99) + valid[8:]
    # 3. Truncated header
    trunc_hdr = valid[:6]
    # 4. Invalid CP tag (99)
    bad_tag = struct.pack(">IHHHB", 0xCAFEBABE, 0, 52, 2, 99)
    # 5. Truncated Utf8
    trunc_utf8 = struct.pack(">IHHHBBH", 0xCAFEBABE, 0, 52, 2, CP_UTF8, 0, 20) + b"abc"
    # 6. Long entry overflowing final CP slot (cp_count = 2, Long needs slots 1 and 2)
    long_overflow = struct.pack(">IHHHBq", 0xCAFEBABE, 0, 52, 2, CP_LONG, 123456)
    # 7. Class referencing unusable slot 2 (second half of Long)
    long_slot_ref = (
        struct.pack(">IHHHBqBH", 0xCAFEBABE, 0, 52, 4, CP_LONG, 7, CP_CLASS, 2)
        + struct.pack(">HHHHHH", ACC_PUBLIC, 3, 0, 0, 0, 0)
    )
    # 8. Invalid CP index 0 in this_class
    bad_idx = struct.pack(">IHHHBH", 0xCAFEBABE, 0, 52, 2, CP_UTF8, 0) + struct.pack(">HHHHHH", ACC_PUBLIC, 0, 0, 0, 0, 0)
    # 9. Trailing garbage byte
    trailing = valid + b"\x00"
    # 10. Exception table entry with end_pc > code_length
    exc_cb = ClassBuilder("BadExc")
    c = CodeBuilder(exc_cb)
    c.op(OP_RETURN)
    code_bytes = c.build()
    bad_exc_body = (
        struct.pack(">HHI", 1, 1, len(code_bytes))
        + code_bytes
        + struct.pack(">HHHHHH", 1, 0, 5, 0, 0, 0)  # end_pc=5 > code_len=1
    )
    bad_exc_attr = struct.pack(">HI", exc_cb.cp_utf8("Code"), len(bad_exc_body)) + bad_exc_body
    exc_cb.methods.append(
        struct.pack(">HHHH", ACC_PUBLIC | ACC_STATIC, exc_cb.cp_utf8("m"), exc_cb.cp_utf8("()V"), 1)
        + bad_exc_attr
    )
    bad_exc = exc_cb.build()

    # 11. Code with max_stack > JVM_MAX_STACK_DEPTH (64)
    st_cb = ClassBuilder("BadStack")
    sc = CodeBuilder(st_cb)
    sc.op(OP_RETURN)
    st_cb.add_method(ACC_PUBLIC | ACC_STATIC, "m", "()V", 200, 1, sc)
    bad_stack = st_cb.build()

    return {
        "BadMagic": bad_magic,
        "BadVersion": bad_ver,
        "TruncHeader": trunc_hdr,
        "BadCpTag": bad_tag,
        "TruncUtf8": trunc_utf8,
        "LongOverflow": long_overflow,
        "LongSlotRef": long_slot_ref,
        "BadCpIndex": bad_idx,
        "TrailingByte": trailing,
        "BadExcRange": bad_exc,
        "BadMaxStack": bad_stack,
    }


def format_c_array(name: str, data: bytes) -> str:
    lines = [f"static const uint8_t {name}[] = {{"]
    for i in range(0, len(data), 12):
        chunk = ", ".join(f"0x{b:02x}" for b in data[i:i + 12])
        lines.append(f"    {chunk},")
    lines.append("};")
    return "\n".join(lines)


def main() -> int:
    if len(sys.argv) != 2:
        print(f"usage: {sys.argv[0]} <out_dir>", file=sys.stderr)
        return 1

    out_dir = sys.argv[1]
    os.makedirs(out_dir, exist_ok=True)

    valid_fixtures = {
        "Base": build_base(),
        "Derived": build_derived(),
        "ObjectTest": build_object_test(),
        "ArrayTest": build_array_test(),
        "ControlTest": build_control_test(),
        "MyAppException": build_my_app_exception(),
        "ExceptionTest": build_exception_test(),
        "CapTest": build_cap_test(),
        "Wave2Test": build_wave2_test(),
        "Wave2BadOps": build_wave2_malformed_ops(),
    }
    bad_fixtures = build_malformed_fixtures()

    header_parts = [
        "/* Auto-generated by user/jvm/mk_class.py -- DO NOT EDIT. */",
        "#ifndef RBT_JVM_FIXTURES_H",
        "#define RBT_JVM_FIXTURES_H",
        "",
        "#include <stdint.h>",
        "",
    ]

    for name, data in valid_fixtures.items():
        path = os.path.join(out_dir, f"{name}.class")
        with open(path, "wb") as f:
            f.write(data)
        header_parts.append(format_c_array(f"g_class_{name}", data))
        header_parts.append("")

    for name, data in bad_fixtures.items():
        path = os.path.join(out_dir, f"bad_{name}.class")
        with open(path, "wb") as f:
            f.write(data)
        header_parts.append(format_c_array(f"g_bad_{name}", data))
        header_parts.append("")

    header_parts.append("#endif /* RBT_JVM_FIXTURES_H */")
    header_path = os.path.join(out_dir, "jvm_fixtures.h")
    with open(header_path, "w", encoding="utf-8") as f:
        f.write("\n".join(header_parts) + "\n")

    print(f"Generated {len(valid_fixtures)} valid and {len(bad_fixtures)} malformed .class fixtures in {out_dir}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
