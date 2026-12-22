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
ACC_INTERFACE = 0x0200
ACC_ABSTRACT = 0x0400

# newarray types
T_BOOLEAN = 4
T_CHAR = 5
T_BYTE = 8
T_SHORT = 9
T_INT = 10
T_LONG = 11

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
OP_LALOAD = 0x2F
OP_AALOAD = 0x32
OP_BALOAD = 0x33
OP_CALOAD = 0x34
OP_SALOAD = 0x35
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
OP_LASTORE = 0x50
OP_AASTORE = 0x53
OP_BASTORE = 0x54
OP_CASTORE = 0x55
OP_SASTORE = 0x56
OP_POP = 0x57
OP_POP2 = 0x58
OP_DUP = 0x59
OP_DUP_X1 = 0x5A
OP_DUP_X2 = 0x5B
OP_DUP2 = 0x5C
OP_SWAP = 0x5F
OP_IADD = 0x60
OP_LADD = 0x61
OP_ISUB = 0x64
OP_LSUB = 0x65
OP_IMUL = 0x68
OP_LMUL = 0x69
OP_IDIV = 0x6C
OP_LDIV = 0x6D
OP_IREM = 0x70
OP_LREM = 0x71
OP_INEG = 0x74
OP_LNEG = 0x75
OP_ISHL = 0x78
OP_LSHL = 0x79
OP_ISHR = 0x7A
OP_LSHR = 0x7B
OP_IUSHR = 0x7C
OP_LUSHR = 0x7D
OP_IAND = 0x7E
OP_LAND = 0x7F
OP_IOR = 0x80
OP_LOR = 0x81
OP_IXOR = 0x82
OP_LXOR = 0x83
OP_IINC = 0x84
OP_I2L = 0x85
OP_L2I = 0x88
OP_I2B = 0x91
OP_I2C = 0x92
OP_I2S = 0x93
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
OP_IF_ACMPEQ = 0xA5
OP_IF_ACMPNE = 0xA6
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
OP_INVOKEINTERFACE = 0xB9
OP_NEW = 0xBB
OP_NEWARRAY = 0xBC
OP_ANEWARRAY = 0xBD
OP_ARRAYLENGTH = 0xBE
OP_ATHROW = 0xBF
OP_CHECKCAST = 0xC0
OP_INSTANCEOF = 0xC1
OP_WIDE = 0xC4
OP_MULTIANEWARRAY = 0xC5
OP_IFNULL = 0xC6
OP_IFNONNULL = 0xC7


class ClassBuilder:
    def __init__(self, this_name: str, super_name: str = "java/lang/Object",
                 access_flags: int = ACC_PUBLIC | ACC_SUPER,
                 major: int = 52, minor: int = 0,
                 interfaces: list[str] | None = None):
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
        self._imethod_map = {}

        self.this_class = self.cp_class(this_name)
        self.super_class = self.cp_class(super_name) if super_name else 0
        self.interfaces = [self.cp_class(i) for i in (interfaces or [])]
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

    def cp_interface_methodref(self, cls: str, name: str, desc: str) -> int:
        key = (cls, name, desc)
        if key in self._imethod_map:
            return self._imethod_map[key]
        cidx = self.cp_class(cls)
        nat = self.cp_nat(name, desc)
        idx = self._add_cp(struct.pack(">BHH", CP_INTERFACE_METHODREF, cidx, nat))
        self._imethod_map[key] = idx
        return idx

    def add_field(self, access: int, name: str, desc: str) -> None:
        self.fields.append(struct.pack(
            ">HHHH", access, self.cp_utf8(name), self.cp_utf8(desc), 0
        ))

    def add_abstract_method(self, access: int, name: str, desc: str) -> None:
        self.methods.append(
            struct.pack(">HHHH", access, self.cp_utf8(name), self.cp_utf8(desc), 0)
        )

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
        out += struct.pack(">HHHH", self.access_flags, self.this_class, self.super_class, len(self.interfaces))
        for iface_idx in self.interfaces:
            out += struct.pack(">H", iface_idx)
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

    def wide_op(self, subop: int, idx: int) -> "CodeBuilder":
        self.buf.append(OP_WIDE)
        self.buf += struct.pack(">BH", subop, idx)
        return self

    def wide_iinc(self, idx: int, delta: int) -> "CodeBuilder":
        self.buf.append(OP_WIDE)
        self.buf += struct.pack(">BHh", OP_IINC, idx, delta)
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

    def ldc_class(self, cls_name: str) -> "CodeBuilder":
        idx = self.cb.cp_class(cls_name)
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

    def multianewarray(self, cls: str, dims: int) -> "CodeBuilder":
        self.buf.append(OP_MULTIANEWARRAY)
        self.buf += struct.pack(">HB", self.cb.cp_class(cls), dims & 0xFF)
        return self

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

    @staticmethod
    def _desc_arg_slots(desc: str) -> int:
        assert desc.startswith("(") and ")" in desc
        i = 1
        slots = 0
        while desc[i] != ")":
            dims = 0
            while desc[i] == "[":
                dims += 1
                i += 1
            ch = desc[i]
            if ch == "L":
                i = desc.index(";", i) + 1
                slots += 1
            elif dims == 0 and ch in ("J", "D"):
                i += 1
                slots += 2
            else:
                i += 1
                slots += 1
        return slots

    def invokeinterface(self, cls: str, name: str, desc: str,
                        count: int | None = None, zero: int = 0) -> "CodeBuilder":
        idx = self.cb.cp_interface_methodref(cls, name, desc)
        if count is None:
            count = 1 + self._desc_arg_slots(desc)
        self.buf.append(OP_INVOKEINTERFACE)
        self.buf += struct.pack(">HBB", idx, count & 0xFF, zero & 0xFF)
        return self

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

    # callPkgOpen()J -> openAsset(0xF694CE8DD5ED3057, 0x69B458AD8C5C2657)
    # Matches kernel Packages/1 store "pal-test" asset "hello.txt" ("from-packages-1", 15 bytes).
    c = CodeBuilder(cb)
    c.ldc_long(0xF694CE8DD5ED3057)
    c.ldc_long(0x69B458AD8C5C2657)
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


def build_base_iface() -> bytes:
    cb = ClassBuilder("BaseIface", access_flags=ACC_PUBLIC | ACC_INTERFACE | ACC_ABSTRACT)
    cb.add_abstract_method(ACC_PUBLIC | ACC_ABSTRACT, "compute", "(I)I")
    return cb.build()


def build_sub_iface() -> bytes:
    cb = ClassBuilder(
        "SubIface",
        access_flags=ACC_PUBLIC | ACC_INTERFACE | ACC_ABSTRACT,
        interfaces=["BaseIface"],
    )
    cb.add_abstract_method(ACC_PUBLIC | ACC_ABSTRACT, "extra", "()I")
    # Default concrete interface method (Java 8+ style).
    c = CodeBuilder(cb)
    c.s1(OP_BIPUSH, 77).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "defVal", "()I", 1, 1, c)
    return cb.build()


def build_extra_iface() -> bytes:
    cb = ClassBuilder("ExtraIface", access_flags=ACC_PUBLIC | ACC_INTERFACE | ACC_ABSTRACT)
    cb.add_abstract_method(ACC_PUBLIC | ACC_ABSTRACT, "tag", "()I")
    cb.add_abstract_method(ACC_PUBLIC | ACC_ABSTRACT, "scaleLong", "(JI)J")
    return cb.build()


def build_impl_a() -> bytes:
    cb = ClassBuilder("ImplA", interfaces=["SubIface", "ExtraIface"])
    cb.add_field(ACC_PUBLIC, "base", "I")

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V")
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).putfield("ImplA", "base", "I")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "(I)V", 2, 2, c)

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).getfield("ImplA", "base", "I").op(OP_ILOAD_1).op(OP_IADD).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "compute", "(I)I", 2, 2, c)

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).getfield("ImplA", "base", "I").iconst(2).op(OP_IMUL).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "extra", "()I", 2, 1, c)

    c = CodeBuilder(cb)
    c.s1(OP_BIPUSH, 101).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "tag", "()I", 1, 1, c)

    # scaleLong(JI)J -> a + (long)b + (long)this.base
    c = CodeBuilder(cb)
    c.op(OP_LLOAD_1).op(OP_ILOAD_3).op(OP_I2L).op(OP_LADD)
    c.op(OP_ALOAD_0).getfield("ImplA", "base", "I").op(OP_I2L).op(OP_LADD)
    c.op(OP_LRETURN)
    cb.add_method(ACC_PUBLIC, "scaleLong", "(JI)J", 4, 4, c)
    return cb.build()


def build_impl_b() -> bytes:
    cb = ClassBuilder("ImplB", interfaces=["BaseIface"])
    cb.add_field(ACC_PUBLIC, "factor", "I")

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V")
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).putfield("ImplB", "factor", "I")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "(I)V", 2, 2, c)

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).getfield("ImplB", "factor", "I").op(OP_ILOAD_1).op(OP_IMUL).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "compute", "(I)I", 2, 2, c)
    return cb.build()


def build_impl_b_child() -> bytes:
    # Inherits BaseIface transitively via ImplB without listing it directly.
    cb = ClassBuilder("ImplBChild", super_name="ImplB")

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).invokespecial("ImplB", "<init>", "(I)V")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "(I)V", 2, 2, c)

    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).getfield("ImplB", "factor", "I").op(OP_ILOAD_1).op(OP_IMUL)
    c.iconst(5).op(OP_IADD).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "compute", "(I)I", 3, 2, c)
    return cb.build()


def build_incomplete_impl() -> bytes:
    # Implements BaseIface but omits compute(I)I -> AbstractMethodError on invokeinterface.
    cb = ClassBuilder("IncompleteImpl", interfaces=["BaseIface"])
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "()V", 1, 1, c)
    return cb.build()


def build_abstract_method_impl() -> bytes:
    # Declares abstract compute(I)I without Code -> AbstractMethodError on invokeinterface.
    cb = ClassBuilder("AbstractMethodImpl", interfaces=["BaseIface"])
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "()V", 1, 1, c)
    cb.add_abstract_method(ACC_PUBLIC | ACC_ABSTRACT, "compute", "(I)I")
    return cb.build()


def build_unrelated_class() -> bytes:
    cb = ClassBuilder("UnrelatedClass")
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "()V", 1, 1, c)
    return cb.build()


def build_wave3_test() -> bytes:
    cb = ClassBuilder("Wave3Test")

    # interfaceDispatch()I ->
    #   a = new ImplA(10): BaseIface.compute(5)=15, SubIface.extra()=20, SubIface.defVal()=77,
    #                      ExtraIface.tag()=101, ExtraIface.scaleLong(1000L, 23)=1033L -> l2i = 1033
    #   b = new ImplB(4):  BaseIface.compute(5)=20
    #   c = new ImplBChild(4): BaseIface.compute(5)=25
    #   total = 15 + 20 + 77 + 101 + 1033 + 20 + 25 = 1291
    c = CodeBuilder(cb)
    c.new("ImplA").op(OP_DUP).s1(OP_BIPUSH, 10).invokespecial("ImplA", "<init>", "(I)V").op(OP_ASTORE_0)
    c.new("ImplB").op(OP_DUP).iconst(4).invokespecial("ImplB", "<init>", "(I)V").op(OP_ASTORE_1)
    c.new("ImplBChild").op(OP_DUP).iconst(4).invokespecial("ImplBChild", "<init>", "(I)V").op(OP_ASTORE_2)
    c.op(OP_ALOAD_0).iconst(5).invokeinterface("BaseIface", "compute", "(I)I")
    c.op(OP_ALOAD_0).invokeinterface("SubIface", "extra", "()I").op(OP_IADD)
    c.op(OP_ALOAD_0).invokeinterface("SubIface", "defVal", "()I").op(OP_IADD)
    c.op(OP_ALOAD_0).invokeinterface("ExtraIface", "tag", "()I").op(OP_IADD)
    c.op(OP_ALOAD_0).ldc_long(1000).s1(OP_BIPUSH, 23).invokeinterface("ExtraIface", "scaleLong", "(JI)J").op(OP_L2I).op(OP_IADD)
    c.op(OP_ALOAD_1).iconst(5).invokeinterface("BaseIface", "compute", "(I)I").op(OP_IADD)
    c.op(OP_ALOAD_2).iconst(5).invokeinterface("BaseIface", "compute", "(I)I").op(OP_IADD)
    c.op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceDispatch", "()I", 6, 3, c)

    # interfaceCastAndInstanceof()I -> 1 if all checks pass
    c = CodeBuilder(cb)
    c.new("ImplA").op(OP_DUP).iconst(3).invokespecial("ImplA", "<init>", "(I)V").op(OP_ASTORE_0)
    c.new("ImplBChild").op(OP_DUP).iconst(2).invokespecial("ImplBChild", "<init>", "(I)V").op(OP_ASTORE_1)
    c.new("UnrelatedClass").op(OP_DUP).invokespecial("UnrelatedClass", "<init>", "()V").op(OP_ASTORE_2)
    # positive instanceof checks
    c.op(OP_ALOAD_0).instanceof("BaseIface").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("SubIface").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("ExtraIface").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_1).instanceof("BaseIface").branch(OP_IFEQ, "fail")
    # negative instanceof checks
    c.op(OP_ALOAD_1).instanceof("SubIface").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_2).instanceof("BaseIface").branch(OP_IFNE, "fail")
    c.op(OP_ACONST_NULL).instanceof("BaseIface").branch(OP_IFNE, "fail")
    # checkcast succeeds & dispatches
    c.op(OP_ALOAD_0).checkcast("BaseIface").iconst(4).invokeinterface("BaseIface", "compute", "(I)I")
    c.iconst(7).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ACONST_NULL).checkcast("SubIface").branch(OP_IFNONNULL, "fail")
    # checkcast failure throws ClassCastException
    c.label("cc_s").op(OP_ALOAD_2).checkcast("BaseIface").op(OP_POP).branch(OP_GOTO, "fail")
    c.label("cc_e").label("cc_h").op(OP_POP)
    c.catch("cc_s", "cc_e", "cc_h", "java/lang/ClassCastException")
    # covariant interface arrays
    c.iconst(2).anewarray("ImplA").instanceof("[LSubIface;").branch(OP_IFEQ, "fail")
    c.iconst(2).anewarray("ImplA").instanceof("[LBaseIface;").branch(OP_IFEQ, "fail")
    c.iconst(2).anewarray("ImplB").instanceof("[LExtraIface;").branch(OP_IFNE, "fail")
    c.iconst(2).anewarray("BaseIface").op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).iconst(0).op(OP_ALOAD_0).op(OP_AASTORE)
    c.op(OP_ALOAD_3).iconst(1).op(OP_ALOAD_1).op(OP_AASTORE)
    c.op(OP_ALOAD_3).iconst(0).op(OP_AALOAD).checkcast("SubIface").invokeinterface("SubIface", "extra", "()I")
    c.iconst(6).branch(OP_IF_ICMPNE, "fail")
    # storing UnrelatedClass into BaseIface[] throws ArrayStoreException
    c.label("as_s").op(OP_ALOAD_3).iconst(0).op(OP_ALOAD_2).op(OP_AASTORE).branch(OP_GOTO, "fail")
    c.label("as_e").label("as_h").op(OP_POP)
    c.catch("as_s", "as_e", "as_h", "java/lang/ArrayStoreException")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceCastAndInstanceof", "()I", 5, 4, c)

    # interfaceNullCaught()I
    c = CodeBuilder(cb)
    c.label("ts").op(OP_ACONST_NULL).iconst(1).invokeinterface("BaseIface", "compute", "(I)I").op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("te").label("th").op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("ts", "te", "th", "java/lang/NullPointerException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceNullCaught", "()I", 3, 1, c)

    # interfaceAbstractMissingCaught()I -> IncompleteImpl lacks compute(I)I
    c = CodeBuilder(cb)
    c.label("ts").new("IncompleteImpl").op(OP_DUP).invokespecial("IncompleteImpl", "<init>", "()V")
    c.iconst(1).invokeinterface("BaseIface", "compute", "(I)I").op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("te").label("th").op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("ts", "te", "th", "java/lang/AbstractMethodError")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceAbstractMissingCaught", "()I", 3, 1, c)

    # interfaceAbstractDeclCaught()I -> AbstractMethodImpl declares abstract compute(I)I
    c = CodeBuilder(cb)
    c.label("ts").new("AbstractMethodImpl").op(OP_DUP).invokespecial("AbstractMethodImpl", "<init>", "()V")
    c.iconst(1).invokeinterface("BaseIface", "compute", "(I)I").op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("te").label("th").op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("ts", "te", "th", "java/lang/IncompatibleClassChangeError")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceAbstractDeclCaught", "()I", 3, 1, c)

    # interfaceNotImplCaught()I -> UnrelatedClass does not implement BaseIface
    c = CodeBuilder(cb)
    c.label("ts").new("UnrelatedClass").op(OP_DUP).invokespecial("UnrelatedClass", "<init>", "()V")
    c.iconst(1).invokeinterface("BaseIface", "compute", "(I)I").op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("te").label("th").op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("ts", "te", "th", "java/lang/IncompatibleClassChangeError")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceNotImplCaught", "()I", 3, 1, c)

    # interfaceOnClassCaught()I -> InterfaceMethodref naming non-interface class ImplA
    c = CodeBuilder(cb)
    c.label("ts").new("ImplA").op(OP_DUP).iconst(1).invokespecial("ImplA", "<init>", "(I)V")
    c.iconst(1).invokeinterface("ImplA", "compute", "(I)I").op(OP_POP).iconst(0).op(OP_IRETURN)
    c.label("te").label("th").op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("ts", "te", "th", "java/lang/IncompatibleClassChangeError")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceOnClassCaught", "()I", 3, 1, c)

    # interfaceUncaughtNpe()V
    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).iconst(1).invokeinterface("BaseIface", "compute", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceUncaughtNpe", "()V", 2, 0, c)

    # interfaceUncaughtAme()V
    c = CodeBuilder(cb)
    c.new("IncompleteImpl").op(OP_DUP).invokespecial("IncompleteImpl", "<init>", "()V")
    c.iconst(1).invokeinterface("BaseIface", "compute", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceUncaughtAme", "()V", 3, 0, c)

    # interfaceUncaughtIcce()V
    c = CodeBuilder(cb)
    c.new("UnrelatedClass").op(OP_DUP).invokespecial("UnrelatedClass", "<init>", "()V")
    c.iconst(1).invokeinterface("BaseIface", "compute", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "interfaceUncaughtIcce", "()V", 3, 0, c)

    # bitwiseAndConvTest()I -> returns 1 if every check matches
    c = CodeBuilder(cb)
    # iand/ior/ixor
    c.ldc_int(0x0F0F00FF).ldc_int(0x00FF0F0F).op(OP_IAND).ldc_int(0x000F000F).branch(OP_IF_ICMPNE, "fail")
    c.ldc_int(0x0F00).ldc_int(0x00F0).op(OP_IOR).ldc_int(0x0FF0).branch(OP_IF_ICMPNE, "fail")
    c.ldc_int(0x0FF0).ldc_int(0x00FF).op(OP_IXOR).ldc_int(0x0F0F).branch(OP_IF_ICMPNE, "fail")
    # ishl with masking (shift by 33 == shift by 1)
    c.iconst(5).iconst(3).op(OP_ISHL).s1(OP_BIPUSH, 40).branch(OP_IF_ICMPNE, "fail")
    c.iconst(3).s1(OP_BIPUSH, 33).op(OP_ISHL).s1(OP_BIPUSH, 6).branch(OP_IF_ICMPNE, "fail")
    c.iconst(7).iconst(0).op(OP_ISHL).iconst(7).branch(OP_IF_ICMPNE, "fail")
    # ishr sign-extension, shift by 0, shift by 32, and INT32_MIN >> 1
    c.s1(OP_BIPUSH, -16).iconst(2).op(OP_ISHR).iconst(-4).branch(OP_IF_ICMPNE, "fail")
    c.s1(OP_BIPUSH, -16).s1(OP_BIPUSH, 32).op(OP_ISHR).s1(OP_BIPUSH, -16).branch(OP_IF_ICMPNE, "fail")
    c.ldc_int(-2147483648).iconst(1).op(OP_ISHR).ldc_int(-1073741824).branch(OP_IF_ICMPNE, "fail")
    c.s1(OP_BIPUSH, 32).iconst(2).op(OP_ISHR).s1(OP_BIPUSH, 8).branch(OP_IF_ICMPNE, "fail")
    # iushr zero-fill
    c.iconst(-1).iconst(1).op(OP_IUSHR).ldc_int(0x7FFFFFFF).branch(OP_IF_ICMPNE, "fail")
    c.ldc_int(-2147483648).iconst(1).op(OP_IUSHR).ldc_int(0x40000000).branch(OP_IF_ICMPNE, "fail")
    c.iconst(-1).s1(OP_BIPUSH, 32).op(OP_IUSHR).iconst(-1).branch(OP_IF_ICMPNE, "fail")
    # i2l sign extension + l2i truncation
    c.iconst(-1).op(OP_I2L).ldc_long(-1).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(0x00000002CAFEBABE).op(OP_L2I).ldc_int(0xCAFEBABE).branch(OP_IF_ICMPNE, "fail")
    # land / lor / lxor
    c.ldc_long(0x00FF00FF0F0F00FF).ldc_long(0x0F0F0F0F00FF0F0F).op(OP_LAND)
    c.ldc_long(0x000F000F000F000F).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(0x0F00000000000000).ldc_long(0x00000000000000F0).op(OP_LOR)
    c.ldc_long(0x0F000000000000F0).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(0x0FF00FF00000FFFF).ldc_long(0x00FF0FF0000000FF).op(OP_LXOR)
    c.ldc_long(0x0F0F00000000FF00).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bitwiseAndConvTest", "()I", 6, 0, c)

    # longBitwiseTest()J -> (-1 i2l) & 0x0000000123456789L | 0x1000000000000000L ^ 0x0000000000000001L
    # = 0x1000000123456788L
    c = CodeBuilder(cb)
    c.iconst(-1).op(OP_I2L)
    c.ldc_long(0x0000000123456789).op(OP_LAND)
    c.ldc_long(0x1000000000000000).op(OP_LOR)
    c.ldc_long(0x0000000000000001).op(OP_LXOR)
    c.op(OP_LRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longBitwiseTest", "()J", 6, 0, c)

    # ldcClassLiteralTest()I -> 1 if all pass
    c = CodeBuilder(cb)
    c.ldc_class("ImplA").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("java/lang/Class").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("java/lang/Object").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("java/lang/String").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/Class", "getName", "()Ljava/lang/String;")
    c.ldc_str("ImplA").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "fail")
    c.ldc_class("java/lang/String").invokevirtual("java/lang/Class", "getName", "()Ljava/lang/String;")
    c.ldc_str("java.lang.String").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "fail")
    c.ldc_class("[I").invokevirtual("java/lang/Class", "getName", "()Ljava/lang/String;")
    c.ldc_str("[I").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "fail")
    c.ldc_class("[LBaseIface;").invokevirtual("java/lang/Class", "getName", "()Ljava/lang/String;")
    c.ldc_str("[LBaseIface;").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).ldc_class("ImplA").invokevirtual("java/lang/Class", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).ldc_class("BaseIface").invokevirtual("java/lang/Class", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "ldcClassLiteralTest", "()I", 4, 1, c)

    # ldcClassDeniedAmbient()I -> bitmask 3
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    c.label("d1_s").ldc_class("java/io/File").op(OP_POP).branch(OP_GOTO, "d2_s")
    c.label("d1_e").label("d1_h").op(OP_POP).op(OP_ILOAD_0).iconst(1).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("d1_s", "d1_e", "d1_h", "java/lang/SecurityException")
    c.label("d2_s").ldc_class("[Ljava/net/Socket;").op(OP_POP).branch(OP_GOTO, "done")
    c.label("d2_e").label("d2_h").op(OP_POP).op(OP_ILOAD_0).iconst(2).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("d2_s", "d2_e", "d2_h", "java/lang/SecurityException")
    c.label("done").op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "ldcClassDeniedAmbient", "()I", 3, 1, c)

    # stringHelpersTest()I -> 1 if all pass
    c = CodeBuilder(cb)
    c.ldc_str("hello").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "length", "()I").iconst(5).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").s1(OP_BIPUSH, ord("h")).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(4).invokevirtual("java/lang/String", "charAt", "(I)C").s1(OP_BIPUSH, ord("o")).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).ldc_str("hello").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).ldc_str("world").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).new("UnrelatedClass").op(OP_DUP).invokespecial("UnrelatedClass", "<init>", "()V")
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "fail")
    # Polymorphic call via java/lang/Object.equals
    c.op(OP_ALOAD_0).ldc_str("hello").invokevirtual("java/lang/Object", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    # Empty string
    c.ldc_str("").invokevirtual("java/lang/String", "length", "()I").branch(OP_IFNE, "fail")
    c.ldc_str("").ldc_str("").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    # Multi-byte UTF-8 BMP string: "café" -> length 4, charAt(3) == 0x00E9
    c.ldc_str("caf\u00e9").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/String", "length", "()I").iconst(4).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_1).iconst(3).invokevirtual("java/lang/String", "charAt", "(I)C").s2(OP_SIPUSH, 0x00E9).branch(OP_IF_ICMPNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringHelpersTest", "()I", 4, 2, c)

    # stringCharAtOobCaught()I -> bitmask 7
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    c.label("o1_s").ldc_str("abc").iconst(-1).invokevirtual("java/lang/String", "charAt", "(I)C").op(OP_POP).branch(OP_GOTO, "o2_s")
    c.label("o1_e").label("o1_h").op(OP_POP).op(OP_ILOAD_0).iconst(1).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("o1_s", "o1_e", "o1_h", "java/lang/StringIndexOutOfBoundsException")
    c.label("o2_s").ldc_str("abc").iconst(3).invokevirtual("java/lang/String", "charAt", "(I)C").op(OP_POP).branch(OP_GOTO, "o3_s")
    c.label("o2_e").label("o2_h").op(OP_POP).op(OP_ILOAD_0).iconst(2).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("o2_s", "o2_e", "o2_h", "java/lang/IndexOutOfBoundsException")
    c.label("o3_s").ldc_str("").iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").op(OP_POP).branch(OP_GOTO, "done")
    c.label("o3_e").label("o3_h").op(OP_POP).op(OP_ILOAD_0).iconst(4).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("o3_s", "o3_e", "o3_h", "java/lang/StringIndexOutOfBoundsException")
    c.label("done").op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringCharAtOobCaught", "()I", 3, 1, c)

    # stringNullCaught()I -> bitmask 7
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    c.label("n1_s").op(OP_ACONST_NULL).invokevirtual("java/lang/String", "length", "()I").op(OP_POP).branch(OP_GOTO, "n2_s")
    c.label("n1_e").label("n1_h").op(OP_POP).op(OP_ILOAD_0).iconst(1).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("n1_s", "n1_e", "n1_h", "java/lang/NullPointerException")
    c.label("n2_s").op(OP_ACONST_NULL).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").op(OP_POP).branch(OP_GOTO, "n3_s")
    c.label("n2_e").label("n2_h").op(OP_POP).op(OP_ILOAD_0).iconst(2).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("n2_s", "n2_e", "n2_h", "java/lang/NullPointerException")
    c.label("n3_s").op(OP_ACONST_NULL).ldc_str("x").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").op(OP_POP).branch(OP_GOTO, "done")
    c.label("n3_e").label("n3_h").op(OP_POP).op(OP_ILOAD_0).iconst(4).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("n3_s", "n3_e", "n3_h", "java/lang/NullPointerException")
    c.label("done").op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringNullCaught", "()I", 3, 1, c)
    return cb.build()


def build_wave4_test() -> bytes:
    """Exercise Wave 4 opcodes, String.substring, and StringBuilder."""
    cb = ClassBuilder("Wave4Test")
    INT64_MIN = -9223372036854775808

    # longArithTest()I -> 1 if every check passes
    c = CodeBuilder(cb)
    # lmul (positive, negative, 64-bit wraparound)
    c.ldc_long(1000000).ldc_long(1000000).op(OP_LMUL).ldc_long(1000000000000).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(-7).ldc_long(6).op(OP_LMUL).ldc_long(-42).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(INT64_MIN).ldc_long(2).op(OP_LMUL).op(OP_LCONST_0).op(OP_LCMP).branch(OP_IFNE, "fail")
    # ldiv (normal, negative truncation, INT64_MIN / -1 wraps to INT64_MIN)
    c.ldc_long(1000000000000).ldc_long(1000000).op(OP_LDIV).ldc_long(1000000).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(-7).ldc_long(2).op(OP_LDIV).ldc_long(-3).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(INT64_MIN).ldc_long(-1).op(OP_LDIV).ldc_long(INT64_MIN).op(OP_LCMP).branch(OP_IFNE, "fail")
    # lrem (normal, negative, INT64_MIN % -1 == 0)
    c.ldc_long(17).ldc_long(5).op(OP_LREM).ldc_long(2).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(-7).ldc_long(2).op(OP_LREM).ldc_long(-1).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(INT64_MIN).ldc_long(-1).op(OP_LREM).op(OP_LCONST_0).op(OP_LCMP).branch(OP_IFNE, "fail")
    # lneg (positive, negative, zero, INT64_MIN wraps to INT64_MIN)
    c.ldc_long(42).op(OP_LNEG).ldc_long(-42).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(-42).op(OP_LNEG).ldc_long(42).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.op(OP_LCONST_0).op(OP_LNEG).op(OP_LCONST_0).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(INT64_MIN).op(OP_LNEG).ldc_long(INT64_MIN).op(OP_LCMP).branch(OP_IFNE, "fail")
    # lshl (basic, >32 bits, masked by 63, shift by 0)
    c.op(OP_LCONST_1).s1(OP_BIPUSH, 40).op(OP_LSHL).ldc_long(1 << 40).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(3).s1(OP_BIPUSH, 65).op(OP_LSHL).ldc_long(6).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(0x123456789ABCDEF0).iconst(0).op(OP_LSHL).ldc_long(0x123456789ABCDEF0).op(OP_LCMP).branch(OP_IFNE, "fail")
    # lshr (sign-extending, shift by 64, INT64_MIN >> 1, positive)
    c.ldc_long(-16).iconst(2).op(OP_LSHR).ldc_long(-4).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(-16).s1(OP_BIPUSH, 64).op(OP_LSHR).ldc_long(-16).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(INT64_MIN).iconst(1).op(OP_LSHR).ldc_long(-4611686018427387904).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(1 << 40).s1(OP_BIPUSH, 40).op(OP_LSHR).op(OP_LCONST_1).op(OP_LCMP).branch(OP_IFNE, "fail")
    # lushr (zero-fill, -1L >>> 63 == 1, shift by 64 == 0, INT64_MIN >>> 1)
    c.ldc_long(-1).s1(OP_BIPUSH, 63).op(OP_LUSHR).op(OP_LCONST_1).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(-1).s1(OP_BIPUSH, 64).op(OP_LUSHR).ldc_long(-1).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.ldc_long(INT64_MIN).iconst(1).op(OP_LUSHR).ldc_long(0x4000000000000000).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longArithTest", "()I", 6, 0, c)

    # longDivZeroCaught()I -> bitmask 3
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    c.label("d1_s").ldc_long(10).op(OP_LCONST_0).op(OP_LDIV).op(OP_POP2).branch(OP_GOTO, "d2_s")
    c.label("d1_e").label("d1_h").op(OP_POP).op(OP_ILOAD_0).iconst(1).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("d1_s", "d1_e", "d1_h", "java/lang/ArithmeticException")
    c.label("d2_s").ldc_long(10).op(OP_LCONST_0).op(OP_LREM).op(OP_POP2).branch(OP_GOTO, "done")
    c.label("d2_e").label("d2_h").op(OP_POP).op(OP_ILOAD_0).iconst(2).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("d2_s", "d2_e", "d2_h", "java/lang/ArithmeticException")
    c.label("done").op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longDivZeroCaught", "()I", 4, 1, c)

    # narrowingTest()I -> 1 if every i2b / i2c / i2s check passes
    c = CodeBuilder(cb)
    c.s1(OP_BIPUSH, 127).op(OP_I2B).s1(OP_BIPUSH, 127).branch(OP_IF_ICMPNE, "fail")
    c.s2(OP_SIPUSH, 128).op(OP_I2B).s1(OP_BIPUSH, -128).branch(OP_IF_ICMPNE, "fail")
    c.s2(OP_SIPUSH, 255).op(OP_I2B).iconst(-1).branch(OP_IF_ICMPNE, "fail")
    c.s2(OP_SIPUSH, -129).op(OP_I2B).s1(OP_BIPUSH, 127).branch(OP_IF_ICMPNE, "fail")
    c.ldc_int(0x12345680).op(OP_I2B).s1(OP_BIPUSH, -128).branch(OP_IF_ICMPNE, "fail")
    # i2c
    c.iconst(-1).op(OP_I2C).ldc_int(65535).branch(OP_IF_ICMPNE, "fail")
    c.ldc_int(0x12345).op(OP_I2C).s2(OP_SIPUSH, 0x2345).branch(OP_IF_ICMPNE, "fail")
    c.s1(OP_BIPUSH, 65).op(OP_I2C).s1(OP_BIPUSH, 65).branch(OP_IF_ICMPNE, "fail")
    # i2s
    c.s2(OP_SIPUSH, 32767).op(OP_I2S).s2(OP_SIPUSH, 32767).branch(OP_IF_ICMPNE, "fail")
    c.ldc_int(32768).op(OP_I2S).s2(OP_SIPUSH, -32768).branch(OP_IF_ICMPNE, "fail")
    c.ldc_int(65535).op(OP_I2S).iconst(-1).branch(OP_IF_ICMPNE, "fail")
    c.ldc_int(0x12348000).op(OP_I2S).s2(OP_SIPUSH, -32768).branch(OP_IF_ICMPNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "narrowingTest", "()I", 3, 0, c)

    # acmpTest()I -> 1 if every if_acmpeq / if_acmpne check passes
    c = CodeBuilder(cb)
    c.ldc_str("same").op(OP_ASTORE_0)
    c.ldc_str("same").op(OP_ASTORE_1) # distinct String instance!
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "fail")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).branch(OP_IF_ACMPEQ, "fail")
    c.op(OP_ACONST_NULL).op(OP_ACONST_NULL).branch(OP_IF_ACMPNE, "fail")
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).branch(OP_IF_ACMPEQ, "fail")
    c.op(OP_ACONST_NULL).op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "fail")
    c.op(OP_ALOAD_0).op(OP_ASTORE_2)
    c.op(OP_ALOAD_0).op(OP_ALOAD_2).branch(OP_IF_ACMPNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "acmpTest", "()I", 3, 3, c)

    # wideOpsTest()I -> tests wide istore/iload/astore/aload/iinc at local 40 & 41 (max_locals=48)
    c = CodeBuilder(cb)
    c.iconst(10).wide_op(OP_ISTORE, 40)
    c.wide_op(OP_ILOAD, 40).s1(OP_BIPUSH, 10).branch(OP_IF_ICMPNE, "fail")
    c.wide_iinc(40, 500)
    c.wide_op(OP_ILOAD, 40).s2(OP_SIPUSH, 510).branch(OP_IF_ICMPNE, "fail")
    c.wide_iinc(40, -1200)
    c.wide_op(OP_ILOAD, 40).s2(OP_SIPUSH, -690).branch(OP_IF_ICMPNE, "fail")
    c.wide_iinc(40, 32767)
    c.wide_op(OP_ILOAD, 40).s2(OP_SIPUSH, 32077).branch(OP_IF_ICMPNE, "fail")
    c.wide_iinc(40, -32768)
    c.wide_op(OP_ILOAD, 40).s2(OP_SIPUSH, -691).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str("wide-ref").wide_op(OP_ASTORE, 41)
    c.wide_op(OP_ALOAD, 41).ldc_str("wide-ref").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wideOpsTest", "()I", 3, 48, c)

    # stringSubstringTest()I -> 1 if all pass
    c = CodeBuilder(cb)
    c.ldc_str("hello world").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(5).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("hello").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).s1(OP_BIPUSH, 6).s1(OP_BIPUSH, 11).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("world").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).iconst(3).iconst(3).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).iconst(0).iconst(0).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "length", "()I").branch(OP_IFNE, "fail")
    # Multi-byte UTF-8 BMP: "café!" -> substring(2, 4) == "fé", substring(3, 4) == "é", substring(4, 5) == "!"
    c.ldc_str("caf\u00e9!").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(2).iconst(4).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("f\u00e9").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_1).iconst(3).iconst(4).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("\u00e9").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_1).iconst(4).iconst(5).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("!").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringSubstringTest", "()I", 4, 2, c)

    # stringSubstringOobCaught()I -> bitmask 31
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    # 1: begin < 0
    c.label("s1_s").ldc_str("abc").iconst(-1).iconst(2).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;").op(OP_POP).branch(OP_GOTO, "s2_s")
    c.label("s1_e").label("s1_h").op(OP_POP).op(OP_ILOAD_0).iconst(1).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("s1_s", "s1_e", "s1_h", "java/lang/StringIndexOutOfBoundsException")
    # 2: end > len
    c.label("s2_s").ldc_str("abc").iconst(0).iconst(4).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;").op(OP_POP).branch(OP_GOTO, "s3_s")
    c.label("s2_e").label("s2_h").op(OP_POP).op(OP_ILOAD_0).iconst(2).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("s2_s", "s2_e", "s2_h", "java/lang/StringIndexOutOfBoundsException")
    # 4: begin > end
    c.label("s3_s").ldc_str("abc").iconst(2).iconst(1).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;").op(OP_POP).branch(OP_GOTO, "s4_s")
    c.label("s3_e").label("s3_h").op(OP_POP).op(OP_ILOAD_0).iconst(4).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("s3_s", "s3_e", "s3_h", "java/lang/IndexOutOfBoundsException")
    # 8: end < 0
    c.label("s4_s").ldc_str("abc").iconst(0).iconst(-1).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;").op(OP_POP).branch(OP_GOTO, "s5_s")
    c.label("s4_e").label("s4_h").op(OP_POP).op(OP_ILOAD_0).s1(OP_BIPUSH, 8).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("s4_s", "s4_e", "s4_h", "java/lang/StringIndexOutOfBoundsException")
    # 16: empty (0, 1)
    c.label("s5_s").ldc_str("").iconst(0).iconst(1).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;").op(OP_POP).branch(OP_GOTO, "done")
    c.label("s5_e").label("s5_h").op(OP_POP).op(OP_ILOAD_0).s1(OP_BIPUSH, 16).op(OP_IADD).op(OP_ISTORE_0)
    c.catch("s5_s", "s5_e", "s5_h", "java/lang/StringIndexOutOfBoundsException")
    c.label("done").op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringSubstringOobCaught", "()I", 4, 1, c)

    # stringBuilderTest()I -> 1 if all pass
    c = CodeBuilder(cb)
    # Empty builder
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("java/lang/StringBuilder").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("java/lang/Object").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("java/lang/String").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).instanceof("java/lang/Throwable").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    # Chaining append(String), append(I) incl. INT32_MIN, 0, null
    c.op(OP_ALOAD_0)
    c.ldc_str("hi:").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.s1(OP_BIPUSH, 42).invokevirtual("java/lang/StringBuilder", "append", "(I)Ljava/lang/StringBuilder;")
    c.ldc_str(":").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.ldc_int(-2147483648).invokevirtual("java/lang/StringBuilder", "append", "(I)Ljava/lang/StringBuilder;")
    c.ldc_str(":").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(I)Ljava/lang/StringBuilder;")
    c.ldc_str(":").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ACONST_NULL).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("hi:42:-2147483648:0:null").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").s1(OP_BIPUSH, 24).branch(OP_IF_ICMPNE, "fail")
    # Growth past initial 64-byte capacity (append 20 chars * 8 = 160 chars)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_1)
    c.iconst(0).op(OP_ISTORE_2)
    c.label("gloop")
    c.op(OP_ILOAD_2).s1(OP_BIPUSH, 8).branch(OP_IF_ICMPGE, "gdone")
    c.op(OP_ALOAD_1).ldc_str("0123456789abcdefghij").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(2, 1).branch(OP_GOTO, "gloop")
    c.label("gdone")
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "length", "()I").s2(OP_SIPUSH, 160).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.s2(OP_SIPUSH, 140).s2(OP_SIPUSH, 160).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("0123456789abcdefghij").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    # UTF-8 multi-byte length on StringBuilder
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("caf\u00e9").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "length", "()I").iconst(4).branch(OP_IF_ICMPNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringBuilderTest", "()I", 4, 3, c)

    # stringBuilderOverflowCaught()I -> exceeds 4096-byte JVM_MAX_STRINGBUILDER_CAP, catches OOM -> 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.iconst(0).op(OP_ISTORE_1)
    c.label("try_s")
    c.label("oloop")
    c.op(OP_ILOAD_1).s1(OP_BIPUSH, 40).branch(OP_IF_ICMPGE, "no_oom")
    c.op(OP_ALOAD_0).ldc_str("A" * 128).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(1, 1).branch(OP_GOTO, "oloop")
    c.label("no_oom")
    c.iconst(0).op(OP_IRETURN)
    c.label("try_e").label("try_h").op(OP_POP).iconst(1).op(OP_IRETURN)
    c.catch("try_s", "try_e", "try_h", "java/lang/OutOfMemoryError")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringBuilderOverflowCaught", "()I", 3, 2, c)

    # stringBuilderGcStress(int iters)I -> repeatedly grows StringBuilder & substrings to stress GC root safety
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1) # sum
    c.iconst(0).op(OP_ISTORE_2) # i
    c.label("sloop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGE, "sdone")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("A" * 40).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.ldc_str("B" * 40).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.ldc_str("C" * 40).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.s1(OP_BIPUSH, 10).s1(OP_BIPUSH, 110).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "length", "()I")
    c.op(OP_ILOAD_1).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1).branch(OP_GOTO, "sloop")
    c.label("sdone")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringBuilderGcStress", "(I)I", 4, 3, c)
    return cb.build()


def build_wave4_malformed_ops() -> bytes:
    """Valid .class container holding out-of-bounds / unsupported wide opcodes."""
    cb = ClassBuilder("Wave4BadOps")

    c = CodeBuilder(cb)
    c.wide_op(OP_ILOAD, 64).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wideIloadOob", "()V", 2, 4, c)

    c = CodeBuilder(cb)
    c.iconst(1).wide_op(OP_ISTORE, 65535).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wideIstoreOobMax", "()V", 2, 4, c)

    c = CodeBuilder(cb)
    c.wide_op(OP_ALOAD, 5).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wideAloadOob", "()V", 2, 5, c)

    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).wide_op(OP_ASTORE, 300).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wideAstoreOob", "()V", 2, 5, c)

    c = CodeBuilder(cb)
    c.wide_iinc(4, 1000).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wideIincOob", "()V", 1, 4, c)

    c = CodeBuilder(cb)
    c.wide_op(0xA9, 0).op(OP_RETURN)  # ret is unsupported
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wideUnsupportedSubop", "()V", 1, 4, c)
    return cb.build()


def build_cap_loaded_demo() -> bytes:
    """Class loaded dynamically via jvm_load_class_from_cap mock Packages/1 store."""
    cb = ClassBuilder("CapLoadedDemo")
    c = CodeBuilder(cb)
    c.op(OP_ILOAD_0).iconst(7).op(OP_IMUL).iconst(3).op(OP_IADD).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "compute", "(I)I", 2, 1, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("pkg-").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(4).invokevirtual("java/lang/StringBuilder", "append", "(I)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.op(OP_ARETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "tag", "()Ljava/lang/String;", 3, 0, c)

    c = CodeBuilder(cb)
    c.invokestatic("CapLoadedDemo", "tag", "()Ljava/lang/String;")
    c.ldc_str("pkg-4").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "verifyTag", "()I", 3, 0, c)
    return cb.build()


def build_evil_ambient_class() -> bytes:
    """Valid .class naming a denied ambient package (java/io/EvilAmbient)."""
    cb = ClassBuilder("java/io/EvilAmbient")
    c = CodeBuilder(cb)
    c.iconst(99).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bad", "()I", 1, 0, c)
    return cb.build()


def build_wave3_malformed_ops() -> bytes:
    """Valid .class container holding malformed invokeinterface / ldc class bytecode."""
    cb = ClassBuilder("Wave3BadOps")

    # 1. invokeinterface with non-zero 4th operand byte
    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).iconst(1).invokeinterface("BaseIface", "compute", "(I)I", count=2, zero=1)
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "invokeIfaceBadZero", "()V", 2, 0, c)

    # 2. invokeinterface with count == 0
    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).iconst(1).invokeinterface("BaseIface", "compute", "(I)I", count=0, zero=0)
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "invokeIfaceZeroCount", "()V", 2, 0, c)

    # 3. invokeinterface with mismatched count (3 instead of 2)
    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).iconst(1).invokeinterface("BaseIface", "compute", "(I)I", count=3, zero=0)
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "invokeIfaceBadCount", "()V", 2, 0, c)

    # 4. invokeinterface referencing Methodref (tag 10) instead of InterfaceMethodref (tag 11)
    c = CodeBuilder(cb)
    mref = cb.cp_methodref("BaseIface", "compute", "(I)I")
    c.op(OP_ACONST_NULL).iconst(1)
    c.buf.append(OP_INVOKEINTERFACE)
    c.buf += struct.pack(">HBB", mref, 2, 0)
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "invokeIfaceWrongCpTag", "()V", 2, 0, c)

    # 5. invokeinterface referencing unloaded interface NoSuchIface
    c = CodeBuilder(cb)
    c.new("UnrelatedClass").op(OP_DUP).invokespecial("UnrelatedClass", "<init>", "()V")
    c.iconst(1).invokeinterface("NoSuchIface", "foo", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "invokeIfaceUnknown", "()V", 3, 0, c)

    # 6. ldc malformed array class descriptor "[Q"
    c = CodeBuilder(cb)
    c.ldc_class("[Q").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "ldcBadClassDesc", "()V", 2, 0, c)

    # 7. ldc unknown class literal "NoSuchClass"
    c = CodeBuilder(cb)
    c.ldc_class("NoSuchClass").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "ldcUnknownClass", "()V", 2, 0, c)
    return cb.build()


def build_wave5_test() -> bytes:
    """Wave 5: dup_x1, dup_x2, strict pop2/lcmp, multianewarray, String/StringBuilder additions."""
    cb = ClassBuilder("Wave5Test")

    # 1. dupX1Test()I: verify dup_x1 ordering on ints and references.
    c = CodeBuilder(cb)
    # [10, 20] -> dup_x1 -> [20, 10, 20]
    c.iconst(10).iconst(20).op(OP_DUP_X1)
    c.iconst(20).branch(OP_IF_ICMPNE, "fail")
    c.iconst(10).branch(OP_IF_ICMPNE, "fail")
    c.iconst(20).branch(OP_IF_ICMPNE, "fail")
    # ref dup_x1: [s1, s2] -> [s2, s1, s2]
    c.ldc_str("A").ldc_str("B").op(OP_DUP_X1)
    c.ldc_str("B").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.ldc_str("A").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.ldc_str("B").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "dupX1Test", "()I", 6, 0, c)

    # 2. dupX2Test()I: verify form 1 (3x cat-1) and form 2 (cat-2 + cat-1).
    c = CodeBuilder(cb)
    # Form 1: [10, 20, 30] -> dup_x2 -> [30, 10, 20, 30]
    c.iconst(10).iconst(20).iconst(30).op(OP_DUP_X2)
    c.iconst(30).branch(OP_IF_ICMPNE, "fail")
    c.iconst(20).branch(OP_IF_ICMPNE, "fail")
    c.iconst(10).branch(OP_IF_ICMPNE, "fail")
    c.iconst(30).branch(OP_IF_ICMPNE, "fail")
    # Form 2: [0x1122334455L, 7] -> dup_x2 -> [7, 0x1122334455L, 7]
    c.ldc_long(0x1122334455).iconst(7).op(OP_DUP_X2)
    c.iconst(7).branch(OP_IF_ICMPNE, "fail")
    c.ldc_long(0x1122334455).op(OP_LCMP).branch(OP_IFNE, "fail")
    c.iconst(7).branch(OP_IF_ICMPNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "dupX2Test", "()I", 6, 0, c)

    # 3. pop2AndLcmpTest()I: strict pop2 (cat-1 pair, cat-2 long) and lcmp edge cases.
    c = CodeBuilder(cb)
    c.iconst(1).iconst(2).op(OP_POP2)
    c.ldc_long(12345678901234).op(OP_POP2)
    c.ldc_str("x").iconst(9).op(OP_POP2)
    # INT64_MIN < INT64_MAX => -1
    c.ldc_long(-(1 << 63)).ldc_long((1 << 63) - 1).op(OP_LCMP).iconst(-1).branch(OP_IF_ICMPNE, "fail")
    # INT64_MAX > INT64_MIN => 1
    c.ldc_long((1 << 63) - 1).ldc_long(-(1 << 63)).op(OP_LCMP).iconst(1).branch(OP_IF_ICMPNE, "fail")
    # INT64_MIN == INT64_MIN => 0
    c.ldc_long(-(1 << 63)).ldc_long(-(1 << 63)).op(OP_LCMP).branch(OP_IFNE, "fail")
    # 0L < 1L => -1, 1L > 0L => 1
    c.op(OP_LCONST_0).op(OP_LCONST_1).op(OP_LCMP).iconst(-1).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_LCONST_1).op(OP_LCONST_0).op(OP_LCMP).iconst(1).branch(OP_IF_ICMPNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "pop2AndLcmpTest", "()I", 6, 0, c)

    # 4. multiNewArrayTest()I: 2D/3D primitive & ref arrays, partial dims, covariance, zero dim.
    c = CodeBuilder(cb)
    # int[3][4] -> local 0
    c.iconst(3).iconst(4).multianewarray("[[I", 2).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("[[I").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("[Ljava/lang/Object;").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("java/lang/Object").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("[[B").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).op(OP_ARRAYLENGTH).iconst(3).branch(OP_IF_ICMPNE, "fail")
    # fill grid[i][j] = i*10 + j, sum = (0+1+2)*40 + 3*(0+1+2+3) = 120 + 18 = 138
    c.iconst(0).op(OP_ISTORE_1)  # i
    c.label("ol")
    c.op(OP_ILOAD_1).iconst(3).branch(OP_IF_ICMPGE, "sum_start")
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).op(OP_AALOAD).op(OP_ARRAYLENGTH).iconst(4).branch(OP_IF_ICMPNE, "fail")
    c.iconst(0).op(OP_ISTORE_2)  # j
    c.label("il")
    c.op(OP_ILOAD_2).iconst(4).branch(OP_IF_ICMPGE, "ol_next")
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).op(OP_AALOAD).op(OP_ILOAD_2)
    c.op(OP_ILOAD_1).iconst(10).op(OP_IMUL).op(OP_ILOAD_2).op(OP_IADD)
    c.op(OP_IASTORE)
    c.iinc(2, 1).branch(OP_GOTO, "il")
    c.label("ol_next")
    c.iinc(1, 1).branch(OP_GOTO, "ol")
    c.label("sum_start")
    c.iconst(0).op(OP_ISTORE_3)  # sum
    c.iconst(0).op(OP_ISTORE_1)
    c.label("sol")
    c.op(OP_ILOAD_1).iconst(3).branch(OP_IF_ICMPGE, "sum_done")
    c.iconst(0).op(OP_ISTORE_2)
    c.label("sil")
    c.op(OP_ILOAD_2).iconst(4).branch(OP_IF_ICMPGE, "sol_next")
    c.op(OP_ILOAD_3)
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).op(OP_AALOAD).op(OP_ILOAD_2).op(OP_IALOAD)
    c.op(OP_IADD).op(OP_ISTORE_3)
    c.iinc(2, 1).branch(OP_GOTO, "sil")
    c.label("sol_next")
    c.iinc(1, 1).branch(OP_GOTO, "sol")
    c.label("sum_done")
    c.op(OP_ILOAD_3).iconst(138).branch(OP_IF_ICMPNE, "fail")
    # byte[2][3] sign-extension check
    c.iconst(2).iconst(3).multianewarray("[[B", 2).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("[[B").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(2).iconst(-5).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(2).op(OP_BALOAD).iconst(-5).branch(OP_IF_ICMPNE, "fail")
    # boolean[2][2]
    c.iconst(2).iconst(2).multianewarray("[[Z", 2).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("[[Z").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).iconst(0).op(OP_AALOAD).iconst(1).iconst(1).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(0).op(OP_AALOAD).iconst(1).op(OP_BALOAD).iconst(1).branch(OP_IF_ICMPNE, "fail")
    # String[2][2][2] (3D full allocation)
    c.iconst(2).iconst(2).iconst(2).multianewarray("[[[Ljava/lang/String;", 3).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("[[[Ljava/lang/String;").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).instanceof("[[[Ljava/lang/Object;").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(0).op(OP_AALOAD).iconst(1).ldc_str("hi").op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(0).op(OP_AALOAD).iconst(1).op(OP_AALOAD)
    c.ldc_str("hi").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    # Partial allocation String[2][3][]
    c.iconst(2).iconst(3).multianewarray("[[[Ljava/lang/String;", 2).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).op(OP_ARRAYLENGTH).iconst(3).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(2).op(OP_AALOAD).branch(OP_IFNONNULL, "fail")
    # Covariant 2D array: Derived[2][2] instanceof Base[][]
    c.iconst(2).iconst(2).multianewarray("[[LDerived;", 2).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("[[LBase;").branch(OP_IFEQ, "fail")
    # Zero outer dim: int[0][5]
    c.iconst(0).iconst(5).multianewarray("[[I", 2).op(OP_ARRAYLENGTH).branch(OP_IFNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayTest", "()I", 6, 4, c)

    # 5. multiNewArrayErrorsCaught()I: bitmask 31
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    # bit 0: int[2][-1] -> NegativeArraySizeException
    c.label("t0_s").iconst(2).iconst(-1).multianewarray("[[I", 2).op(OP_POP).label("t0_e").branch(OP_GOTO, "t1_s")
    c.label("t0_h").op(OP_POP).op(OP_ILOAD_0).iconst(1).op(OP_IOR).op(OP_ISTORE_0)
    c.catch("t0_s", "t0_e", "t0_h", "java/lang/NegativeArraySizeException")
    # bit 1: int[0][-1] -> NegativeArraySizeException even when outer dim == 0
    c.label("t1_s").iconst(0).iconst(-1).multianewarray("[[I", 2).op(OP_POP).label("t1_e").branch(OP_GOTO, "t2_s")
    c.label("t1_h").op(OP_POP).op(OP_ILOAD_0).iconst(2).op(OP_IOR).op(OP_ISTORE_0)
    c.catch("t1_s", "t1_e", "t1_h", "java/lang/NegativeArraySizeException")
    # bit 2: [[Ljava/io/File; -> SecurityException
    c.label("t2_s").iconst(1).iconst(1).multianewarray("[[Ljava/io/File;", 2).op(OP_POP).label("t2_e").branch(OP_GOTO, "t3_s")
    c.label("t2_h").op(OP_POP).op(OP_ILOAD_0).iconst(4).op(OP_IOR).op(OP_ISTORE_0)
    c.catch("t2_s", "t2_e", "t2_h", "java/lang/SecurityException")
    # bit 3: [[[Ljava/net/Socket; -> SecurityException
    c.label("t3_s").iconst(1).iconst(1).multianewarray("[[[Ljava/net/Socket;", 2).op(OP_POP).label("t3_e").branch(OP_GOTO, "t4_s")
    c.label("t3_h").op(OP_POP).op(OP_ILOAD_0).iconst(8).op(OP_IOR).op(OP_ISTORE_0)
    c.catch("t3_s", "t3_e", "t3_h", "java/lang/SecurityException")
    # bit 4: storing Base[] into Derived[][] -> ArrayStoreException
    c.iconst(1).iconst(1).multianewarray("[[LDerived;", 2).op(OP_ASTORE_1)
    c.label("t4_s")
    c.op(OP_ALOAD_1).iconst(0).iconst(1).anewarray("Base").op(OP_AASTORE)
    c.label("t4_e").branch(OP_GOTO, "done")
    c.label("t4_h").op(OP_POP).op(OP_ILOAD_0).iconst(16).op(OP_IOR).op(OP_ISTORE_0)
    c.catch("t4_s", "t4_e", "t4_h", "java/lang/ArrayStoreException")
    c.label("done").op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayErrorsCaught", "()I", 6, 2, c)

    # 6. stringOpsTest()I: indexOf(I), indexOf(String), startsWith, endsWith, valueOf(I/J).
    c = CodeBuilder(cb)
    # UTF-8 string "a\u00e9b\u4e2dc" (indices: 0='a', 1=0x00e9, 2='b', 3=0x4e2d, 4='c')
    u_str = "a\u00e9b\u4e2dc"
    c.ldc_str(u_str).iconst(ord('a')).invokevirtual("java/lang/String", "indexOf", "(I)I").branch(OP_IFNE, "fail")
    c.ldc_str(u_str).iconst(0x00E9).invokevirtual("java/lang/String", "indexOf", "(I)I").iconst(1).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str(u_str).iconst(ord('b')).invokevirtual("java/lang/String", "indexOf", "(I)I").iconst(2).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str(u_str).iconst(0x4E2D).invokevirtual("java/lang/String", "indexOf", "(I)I").iconst(3).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str(u_str).iconst(ord('c')).invokevirtual("java/lang/String", "indexOf", "(I)I").iconst(4).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str(u_str).iconst(ord('z')).invokevirtual("java/lang/String", "indexOf", "(I)I").iconst(-1).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str(u_str).iconst(-1).invokevirtual("java/lang/String", "indexOf", "(I)I").iconst(-1).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str(u_str).ldc_int(0x10000).invokevirtual("java/lang/String", "indexOf", "(I)I").iconst(-1).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str("").iconst(ord('a')).invokevirtual("java/lang/String", "indexOf", "(I)I").iconst(-1).branch(OP_IF_ICMPNE, "fail")
    # indexOf(String)
    c.ldc_str(u_str).ldc_str("").invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;)I").branch(OP_IFNE, "fail")
    c.ldc_str("").ldc_str("").invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;)I").branch(OP_IFNE, "fail")
    c.ldc_str(u_str).ldc_str("a\u00e9").invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;)I").branch(OP_IFNE, "fail")
    c.ldc_str(u_str).ldc_str("\u00e9b").invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;)I").iconst(1).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str(u_str).ldc_str("b\u4e2dc").invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;)I").iconst(2).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str(u_str).ldc_str("xyz").invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;)I").iconst(-1).branch(OP_IF_ICMPNE, "fail")
    c.ldc_str("ab").ldc_str("abcd").invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;)I").iconst(-1).branch(OP_IF_ICMPNE, "fail")
    # startsWith / endsWith
    c.ldc_str(u_str).ldc_str("").invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;)Z").branch(OP_IFEQ, "fail")
    c.ldc_str(u_str).ldc_str("a\u00e9").invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;)Z").branch(OP_IFEQ, "fail")
    c.ldc_str(u_str).ldc_str("\u00e9b").invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;)Z").branch(OP_IFNE, "fail")
    c.ldc_str("a").ldc_str("ab").invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;)Z").branch(OP_IFNE, "fail")
    c.ldc_str(u_str).ldc_str("").invokevirtual("java/lang/String", "endsWith", "(Ljava/lang/String;)Z").branch(OP_IFEQ, "fail")
    c.ldc_str(u_str).ldc_str("\u4e2dc").invokevirtual("java/lang/String", "endsWith", "(Ljava/lang/String;)Z").branch(OP_IFEQ, "fail")
    c.ldc_str(u_str).ldc_str("\u4e2d").invokevirtual("java/lang/String", "endsWith", "(Ljava/lang/String;)Z").branch(OP_IFNE, "fail")
    c.ldc_str("b").ldc_str("ab").invokevirtual("java/lang/String", "endsWith", "(Ljava/lang/String;)Z").branch(OP_IFNE, "fail")
    # valueOf(I) including INT32_MIN and INT32_MAX
    c.iconst(0).invokestatic("java/lang/String", "valueOf", "(I)Ljava/lang/String;")
    c.ldc_str("0").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.iconst(-12345).invokestatic("java/lang/String", "valueOf", "(I)Ljava/lang/String;")
    c.ldc_str("-12345").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.ldc_int(-2147483648).invokestatic("java/lang/String", "valueOf", "(I)Ljava/lang/String;")
    c.ldc_str("-2147483648").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.ldc_int(2147483647).invokestatic("java/lang/String", "valueOf", "(I)Ljava/lang/String;")
    c.ldc_str("2147483647").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    # valueOf(J) including INT64_MIN and INT64_MAX
    c.op(OP_LCONST_0).invokestatic("java/lang/String", "valueOf", "(J)Ljava/lang/String;")
    c.ldc_str("0").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.ldc_long(-(1 << 63)).invokestatic("java/lang/String", "valueOf", "(J)Ljava/lang/String;")
    c.ldc_str("-9223372036854775808").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.ldc_long((1 << 63) - 1).invokestatic("java/lang/String", "valueOf", "(J)Ljava/lang/String;")
    c.ldc_str("9223372036854775807").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringOpsTest", "()I", 6, 0, c)

    # 7. stringOpsNullCaught()I: bitmask 7 (NPE on indexOf/startsWith/endsWith null arg)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    c.label("s0_s").ldc_str("abc").op(OP_ACONST_NULL).invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;)I").op(OP_POP).label("s0_e").branch(OP_GOTO, "s1_s")
    c.label("s0_h").op(OP_POP).op(OP_ILOAD_0).iconst(1).op(OP_IOR).op(OP_ISTORE_0)
    c.catch("s0_s", "s0_e", "s0_h", "java/lang/NullPointerException")
    c.label("s1_s").ldc_str("abc").op(OP_ACONST_NULL).invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;)Z").op(OP_POP).label("s1_e").branch(OP_GOTO, "s2_s")
    c.label("s1_h").op(OP_POP).op(OP_ILOAD_0).iconst(2).op(OP_IOR).op(OP_ISTORE_0)
    c.catch("s1_s", "s1_e", "s1_h", "java/lang/NullPointerException")
    c.label("s2_s").ldc_str("abc").op(OP_ACONST_NULL).invokevirtual("java/lang/String", "endsWith", "(Ljava/lang/String;)Z").op(OP_POP).label("s2_e").branch(OP_GOTO, "done")
    c.label("s2_h").op(OP_POP).op(OP_ILOAD_0).iconst(4).op(OP_IOR).op(OP_ISTORE_0)
    c.catch("s2_s", "s2_e", "s2_h", "java/lang/NullPointerException")
    c.label("done").op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringOpsNullCaught", "()I", 4, 1, c)

    # 8. stringBuilderW5Test()I: append(J), append(C) incl. MUTF-8 null/BMP, bounded OOM.
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_LCONST_0).invokevirtual("java/lang/StringBuilder", "append", "(J)Ljava/lang/StringBuilder;")
    c.iconst(ord(' ')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.ldc_long(-(1 << 63)).invokevirtual("java/lang/StringBuilder", "append", "(J)Ljava/lang/StringBuilder;")
    c.iconst(ord(' ')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.ldc_long((1 << 63) - 1).invokevirtual("java/lang/StringBuilder", "append", "(J)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("0 -9223372036854775808 9223372036854775807")
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    # append(C) round-trip: ASCII + 2-byte + 3-byte + MUTF-8 NUL
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(ord('A')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.iconst(0x00E9).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.iconst(0x4E2D).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "length", "()I").iconst(4).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").iconst(ord('A')).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(1).invokevirtual("java/lang/String", "charAt", "(I)C").iconst(0x00E9).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(2).invokevirtual("java/lang/String", "charAt", "(I)C").iconst(0x4E2D).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(3).invokevirtual("java/lang/String", "charAt", "(I)C").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/String", "indexOf", "(I)I").iconst(3).branch(OP_IF_ICMPNE, "fail")
    # Overflow test: fill to 4096 bytes then append(J) and append(C) must throw OOM
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_1)
    c.iconst(0).op(OP_ISTORE_2)
    c.label("fill")
    c.op(OP_ILOAD_2).iconst(64).branch(OP_IF_ICMPGE, "fill_done")
    c.op(OP_ALOAD_1).ldc_str("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(2, 1).branch(OP_GOTO, "fill")
    c.label("fill_done")
    c.iconst(0).op(OP_ISTORE_3)
    c.label("ov0_s").op(OP_ALOAD_1).op(OP_LCONST_0).invokevirtual("java/lang/StringBuilder", "append", "(J)Ljava/lang/StringBuilder;").op(OP_POP).label("ov0_e").branch(OP_GOTO, "ov1_s")
    c.label("ov0_h").op(OP_POP).op(OP_ILOAD_3).iconst(1).op(OP_IOR).op(OP_ISTORE_3)
    c.catch("ov0_s", "ov0_e", "ov0_h", "java/lang/OutOfMemoryError")
    c.label("ov1_s").op(OP_ALOAD_1).iconst(ord('x')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;").op(OP_POP).label("ov1_e").branch(OP_GOTO, "ov_done")
    c.label("ov1_h").op(OP_POP).op(OP_ILOAD_3).iconst(2).op(OP_IOR).op(OP_ISTORE_3)
    c.catch("ov1_s", "ov1_e", "ov1_h", "java/lang/OutOfMemoryError")
    c.label("ov_done")
    c.op(OP_ILOAD_3).iconst(3).branch(OP_IF_ICMPNE, "fail")
    c.iconst(1).op(OP_IRETURN)
    c.label("fail").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringBuilderW5Test", "()I", 6, 4, c)

    # 9. multiNewArrayGcStress(I)I: repeatedly allocate 4x4 int[][] in tight arena.
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)  # i
    c.iconst(0).op(OP_ISTORE_2)  # sum
    c.label("loop")
    c.op(OP_ILOAD_1).op(OP_ILOAD_0).branch(OP_IF_ICMPGE, "done")
    c.iconst(4).iconst(4).multianewarray("[[I", 2).op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).iconst(0).op(OP_AALOAD).iconst(0).op(OP_ILOAD_1).op(OP_IASTORE)
    c.op(OP_ALOAD_3).iconst(3).op(OP_AALOAD).iconst(3).iconst(1).op(OP_IASTORE)
    c.op(OP_ILOAD_2)
    c.op(OP_ALOAD_3).iconst(0).op(OP_AALOAD).iconst(0).op(OP_IALOAD).op(OP_IADD)
    c.op(OP_ALOAD_3).iconst(3).op(OP_AALOAD).iconst(3).op(OP_IALOAD).op(OP_IADD)
    c.op(OP_ISTORE_2)
    c.iinc(1, 1).branch(OP_GOTO, "loop")
    c.label("done").op(OP_ILOAD_2).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayGcStress", "(I)I", 6, 4, c)

    return cb.build()


def build_wave5_malformed_ops() -> bytes:
    """Negative runtime tests for Wave 5 opcodes."""
    cb = ClassBuilder("Wave5BadOps")

    c = CodeBuilder(cb)
    c.iconst(1).op(OP_LCONST_0).op(OP_DUP_X1).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "dupX1WithLong", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).op(OP_DUP_X1).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "dupX1Underflow", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(2).op(OP_LCONST_0).op(OP_DUP_X2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "dupX2LongTop", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.op(OP_LCONST_0).iconst(1).iconst(2).op(OP_DUP_X2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "dupX2Cat1Cat1Long", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.op(OP_LCONST_0).iconst(1).op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "pop2MismatchedPair", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.op(OP_LCONST_0).iconst(1).op(OP_LCMP).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "lcmpWithInt", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).multianewarray("[[I", 0).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayZeroDims", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(1).iconst(1).multianewarray("[[I", 3).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayTooManyDims", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).multianewarray("java/lang/String", 1).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayNonArrayDesc", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(1).multianewarray("[[Q", 2).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayBadDesc", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(1).multianewarray("[[LNoSuchCls;", 2).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayUnknownClass", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(1).multianewarray("[[F", 2).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayUnsupportedPrim", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).multianewarray("[[I", 2).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayUnderflow", "()V", 4, 0, c)

    return cb.build()


def build_wave6_test() -> bytes:
    """Wave 6: java/util/Arrays.copyOf/fill and char[]/short[]/long[] primitive arrays."""
    cb = ClassBuilder("Wave6Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    # arraysCopyOfIntTest()I -> returns 1
    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_INT).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(10).op(OP_IASTORE)
    c.op(OP_ALOAD_0).iconst(1).iconst(20).op(OP_IASTORE)
    c.op(OP_ALOAD_0).iconst(2).iconst(30).op(OP_IASTORE)
    # Extend to length 5
    c.op(OP_ALOAD_0).iconst(5)
    c.invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(5).branch(OP_IF_ICMPEQ, "l1")
    fail_ret(c, 10)
    c.label("l1")
    c.op(OP_ALOAD_1).iconst(0).op(OP_IALOAD).iconst(10).branch(OP_IF_ICMPEQ, "l2")
    fail_ret(c, 11)
    c.label("l2")
    c.op(OP_ALOAD_1).iconst(2).op(OP_IALOAD).iconst(30).branch(OP_IF_ICMPEQ, "l3")
    fail_ret(c, 12)
    c.label("l3")
    c.op(OP_ALOAD_1).iconst(3).op(OP_IALOAD).branch(OP_IFEQ, "l4")
    fail_ret(c, 13)
    c.label("l4")
    c.op(OP_ALOAD_1).iconst(4).op(OP_IALOAD).branch(OP_IFEQ, "l5")
    fail_ret(c, 14)
    # Mutate copy and verify original unaliased
    c.label("l5")
    c.op(OP_ALOAD_1).iconst(0).iconst(99).op(OP_IASTORE)
    c.op(OP_ALOAD_0).iconst(0).op(OP_IALOAD).iconst(10).branch(OP_IF_ICMPEQ, "l6")
    fail_ret(c, 15)
    # Truncate to length 2
    c.label("l6")
    c.op(OP_ALOAD_0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "l7")
    fail_ret(c, 16)
    c.label("l7")
    c.op(OP_ALOAD_2).iconst(1).op(OP_IALOAD).iconst(20).branch(OP_IF_ICMPEQ, "l8")
    fail_ret(c, 17)
    # Zero length copy
    c.label("l8")
    c.op(OP_ALOAD_0).iconst(0)
    c.invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_ARRAYLENGTH)
    c.branch(OP_IFEQ, "ok")
    fail_ret(c, 18)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysCopyOfIntTest", "()I", 6, 3, c)

    # arraysCopyOfByteTest()I -> returns 1
    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_BYTE).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(-5).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(1).iconst(42).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(2).iconst(127).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(5)
    c.invokestatic("java/util/Arrays", "copyOf", "([BI)[B").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(5).branch(OP_IF_ICMPEQ, "b1")
    fail_ret(c, 20)
    c.label("b1")
    c.op(OP_ALOAD_1).iconst(0).op(OP_BALOAD).iconst(-5).branch(OP_IF_ICMPEQ, "b2")
    fail_ret(c, 21)
    c.label("b2")
    c.op(OP_ALOAD_1).iconst(1).op(OP_BALOAD).iconst(42).branch(OP_IF_ICMPEQ, "b3")
    fail_ret(c, 22)
    c.label("b3")
    c.op(OP_ALOAD_1).iconst(2).op(OP_BALOAD).iconst(127).branch(OP_IF_ICMPEQ, "b4")
    fail_ret(c, 23)
    c.label("b4")
    c.op(OP_ALOAD_1).iconst(3).op(OP_BALOAD).branch(OP_IFEQ, "b5")
    fail_ret(c, 24)
    c.label("b5")
    c.op(OP_ALOAD_1).iconst(4).op(OP_BALOAD).branch(OP_IFEQ, "b6")
    fail_ret(c, 25)
    c.label("b6")
    c.op(OP_ALOAD_1).iconst(0).iconst(9).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(0).op(OP_BALOAD).iconst(-5).branch(OP_IF_ICMPEQ, "b7")
    fail_ret(c, 26)
    c.label("b7")
    c.op(OP_ALOAD_0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOf", "([BI)[B").op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "b8")
    fail_ret(c, 27)
    c.label("b8")
    c.op(OP_ALOAD_0).iconst(0)
    c.invokestatic("java/util/Arrays", "copyOf", "([BI)[B").op(OP_ARRAYLENGTH)
    c.branch(OP_IFEQ, "ok")
    fail_ret(c, 28)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysCopyOfByteTest", "()I", 6, 3, c)

    # arraysCopyOfObjectTest()I -> returns 1
    c = CodeBuilder(cb)
    c.iconst(2).anewarray("java/lang/Object").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_str("ab").op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(1).ldc_str("cd").op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(4)
    c.invokestatic("java/util/Arrays", "copyOf", "([Ljava/lang/Object;I)[Ljava/lang/Object;")
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(4).branch(OP_IF_ICMPEQ, "o1")
    fail_ret(c, 30)
    c.label("o1")
    c.op(OP_ALOAD_1).iconst(0).op(OP_AALOAD).ldc_str("ab").branch(OP_IF_ACMPEQ, "o2")
    # String literals may be distinct objects; compare via equals
    c.op(OP_ALOAD_1).iconst(0).op(OP_AALOAD).checkcast("java/lang/String")
    c.ldc_str("ab").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "o2")
    fail_ret(c, 31)
    c.label("o2")
    c.op(OP_ALOAD_1).iconst(2).op(OP_AALOAD).branch(OP_IFNULL, "o3")
    fail_ret(c, 32)
    c.label("o3")
    c.op(OP_ALOAD_1).iconst(3).op(OP_AALOAD).branch(OP_IFNULL, "o4")
    fail_ret(c, 33)
    # Truncate to 1 and copy to 0
    c.label("o4")
    c.op(OP_ALOAD_0).iconst(1)
    c.invokestatic("java/util/Arrays", "copyOf", "([Ljava/lang/Object;I)[Ljava/lang/Object;")
    c.op(OP_ARRAYLENGTH).iconst(1).branch(OP_IF_ICMPEQ, "o5")
    fail_ret(c, 34)
    c.label("o5")
    c.op(OP_ALOAD_0).iconst(0)
    c.invokestatic("java/util/Arrays", "copyOf", "([Ljava/lang/Object;I)[Ljava/lang/Object;")
    c.op(OP_ARRAYLENGTH).branch(OP_IFEQ, "o6")
    fail_ret(c, 35)
    # Component type preservation: Base[] copied via copyOf([Object;I)[Object; stays Base[]
    c.label("o6")
    c.iconst(1).anewarray("Base").op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).iconst(0).new("Derived").op(OP_DUP)
    c.iconst(7).iconst(11)
    c.invokespecial("Derived", "<init>", "(II)V")
    c.op(OP_AASTORE)
    c.op(OP_ALOAD_2).iconst(3)
    c.invokestatic("java/util/Arrays", "copyOf", "([Ljava/lang/Object;I)[Ljava/lang/Object;")
    c.op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).instanceof("[LBase;").branch(OP_IFNE, "o7")
    fail_ret(c, 36)
    c.label("o7")
    c.op(OP_ALOAD_3).instanceof("[Ljava/lang/Object;").branch(OP_IFNE, "o8")
    fail_ret(c, 37)
    # Storing String into Base[] copy must throw ArrayStoreException
    c.label("o8")
    c.label("t_ase")
    c.op(OP_ALOAD_3).iconst(1).ldc_str("nope").op(OP_AASTORE)
    c.label("e_ase")
    fail_ret(c, 38)
    c.label("h_ase")
    c.op(OP_POP)
    c.iconst(1).op(OP_IRETURN)
    c.catch("t_ase", "e_ase", "h_ase", "java/lang/ArrayStoreException")
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysCopyOfObjectTest", "()I", 8, 4, c)

    # arraysFillTest()I -> returns 1
    c = CodeBuilder(cb)
    c.iconst(4).u1(OP_NEWARRAY, T_INT).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(77).invokestatic("java/util/Arrays", "fill", "([II)V")
    c.op(OP_ALOAD_0).iconst(0).op(OP_IALOAD).iconst(77).branch(OP_IF_ICMPEQ, "f1")
    fail_ret(c, 40)
    c.label("f1")
    c.op(OP_ALOAD_0).iconst(3).op(OP_IALOAD).iconst(77).branch(OP_IF_ICMPEQ, "f2")
    fail_ret(c, 41)
    # Zero-length int[]
    c.label("f2")
    c.iconst(0).u1(OP_NEWARRAY, T_INT).iconst(55)
    c.invokestatic("java/util/Arrays", "fill", "([II)V")
    # byte[] fill with ([BI)V
    c.iconst(3).u1(OP_NEWARRAY, T_BYTE).op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(-3).invokestatic("java/util/Arrays", "fill", "([BI)V")
    c.op(OP_ALOAD_1).iconst(0).op(OP_BALOAD).iconst(-3).branch(OP_IF_ICMPEQ, "f3")
    fail_ret(c, 42)
    c.label("f3")
    c.op(OP_ALOAD_1).iconst(2).op(OP_BALOAD).iconst(-3).branch(OP_IF_ICMPEQ, "f4")
    fail_ret(c, 43)
    # byte[] fill with javac descriptor ([BB)V and zero-length byte[]
    c.label("f4")
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).iconst(0x55).invokestatic("java/util/Arrays", "fill", "([BB)V")
    c.op(OP_ALOAD_2).iconst(1).op(OP_BALOAD).iconst(0x55).branch(OP_IF_ICMPEQ, "f5")
    fail_ret(c, 44)
    c.label("f5")
    c.iconst(0).u1(OP_NEWARRAY, T_BYTE).iconst(1)
    c.invokestatic("java/util/Arrays", "fill", "([BI)V")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysFillTest", "()I", 6, 3, c)

    # arraysErrorsCaught()I -> bitmask 127
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)

    def catch_bit(name: str, emit_try, exc: str, bit: int) -> None:
        c.label(f"t_{name}")
        emit_try()
        c.label(f"e_{name}")
        c.branch(OP_GOTO, f"a_{name}")
        c.label(f"h_{name}")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).iconst(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"a_{name}")
        c.catch(f"t_{name}", f"e_{name}", f"h_{name}", exc)

    catch_bit("ci_npe", lambda: c.op(OP_ACONST_NULL).iconst(2)
              .invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_POP),
              "java/lang/NullPointerException", 1)
    catch_bit("cb_npe", lambda: c.op(OP_ACONST_NULL).iconst(2)
              .invokestatic("java/util/Arrays", "copyOf", "([BI)[B").op(OP_POP),
              "java/lang/NullPointerException", 2)
    catch_bit("co_npe", lambda: c.op(OP_ACONST_NULL).iconst(2)
              .invokestatic("java/util/Arrays", "copyOf", "([Ljava/lang/Object;I)[Ljava/lang/Object;").op(OP_POP),
              "java/lang/NullPointerException", 4)
    catch_bit("ci_neg", lambda: c.iconst(2).u1(OP_NEWARRAY, T_INT).iconst(-1)
              .invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_POP),
              "java/lang/NegativeArraySizeException", 8)
    catch_bit("cb_neg", lambda: c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(-1)
              .invokestatic("java/util/Arrays", "copyOf", "([BI)[B").op(OP_POP),
              "java/lang/NegativeArraySizeException", 16)
    catch_bit("co_neg", lambda: c.iconst(2).anewarray("java/lang/Object").iconst(-1)
              .invokestatic("java/util/Arrays", "copyOf", "([Ljava/lang/Object;I)[Ljava/lang/Object;").op(OP_POP),
              "java/lang/NegativeArraySizeException", 32)
    catch_bit("fi_npe", lambda: c.op(OP_ACONST_NULL).iconst(1)
              .invokestatic("java/util/Arrays", "fill", "([II)V"),
              "java/lang/NullPointerException", 64)
    catch_bit("fb_npe", lambda: c.op(OP_ACONST_NULL).iconst(1)
              .invokestatic("java/util/Arrays", "fill", "([BI)V"),
              "java/lang/NullPointerException", 128)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysErrorsCaught", "()I", 6, 1, c)

    # primArraysCharShortLongTest()I -> returns 1
    c = CodeBuilder(cb)
    # char[]
    c.iconst(4).u1(OP_NEWARRAY, T_CHAR).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).op(OP_ARRAYLENGTH).iconst(4).branch(OP_IF_ICMPEQ, "c0")
    fail_ret(c, 50)
    c.label("c0")
    c.op(OP_ALOAD_0).iconst(0).op(OP_CALOAD).branch(OP_IFEQ, "c1")
    fail_ret(c, 51)
    c.label("c1")
    c.op(OP_ALOAD_0).iconst(0).iconst(-1).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(1).ldc_int(0x12345).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(2).ldc_int(0x8000).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(3).iconst(0x41).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(0).op(OP_CALOAD).ldc_int(0xFFFF).branch(OP_IF_ICMPEQ, "c2")
    fail_ret(c, 52)
    c.label("c2")
    c.op(OP_ALOAD_0).iconst(1).op(OP_CALOAD).ldc_int(0x2345).branch(OP_IF_ICMPEQ, "c3")
    fail_ret(c, 53)
    c.label("c3")
    c.op(OP_ALOAD_0).iconst(2).op(OP_CALOAD).ldc_int(0x8000).branch(OP_IF_ICMPEQ, "c4")
    fail_ret(c, 54)
    c.label("c4")
    c.op(OP_ALOAD_0).instanceof("[C").branch(OP_IFNE, "c5")
    fail_ret(c, 55)
    c.label("c5")
    c.op(OP_ALOAD_0).instanceof("java/lang/Object").branch(OP_IFNE, "c6")
    fail_ret(c, 56)
    c.label("c6")
    c.op(OP_ALOAD_0).instanceof("[S").branch(OP_IFEQ, "c7")
    fail_ret(c, 57)
    c.label("c7")
    c.op(OP_ALOAD_0).checkcast("[C").checkcast("java/lang/Object").op(OP_POP)

    # short[]
    c.iconst(4).u1(OP_NEWARRAY, T_SHORT).op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(4).branch(OP_IF_ICMPEQ, "s0")
    fail_ret(c, 60)
    c.label("s0")
    c.op(OP_ALOAD_1).iconst(0).op(OP_SALOAD).branch(OP_IFEQ, "s1")
    fail_ret(c, 61)
    c.label("s1")
    c.op(OP_ALOAD_1).iconst(0).ldc_int(0x8000).op(OP_SASTORE)
    c.op(OP_ALOAD_1).iconst(1).ldc_int(0x7FFF).op(OP_SASTORE)
    c.op(OP_ALOAD_1).iconst(2).ldc_int(0x1FFFF).op(OP_SASTORE)
    c.op(OP_ALOAD_1).iconst(3).iconst(7).op(OP_SASTORE)
    c.op(OP_ALOAD_1).iconst(0).op(OP_SALOAD).ldc_int(-32768).branch(OP_IF_ICMPEQ, "s2")
    fail_ret(c, 62)
    c.label("s2")
    c.op(OP_ALOAD_1).iconst(1).op(OP_SALOAD).ldc_int(32767).branch(OP_IF_ICMPEQ, "s3")
    fail_ret(c, 63)
    c.label("s3")
    c.op(OP_ALOAD_1).iconst(2).op(OP_SALOAD).iconst(-1).branch(OP_IF_ICMPEQ, "s4")
    fail_ret(c, 64)
    c.label("s4")
    c.op(OP_ALOAD_1).instanceof("[S").branch(OP_IFNE, "s5")
    fail_ret(c, 65)
    c.label("s5")
    c.op(OP_ALOAD_1).instanceof("java/lang/Object").branch(OP_IFNE, "s6")
    fail_ret(c, 66)
    c.label("s6")
    c.op(OP_ALOAD_1).instanceof("[C").branch(OP_IFEQ, "s7")
    fail_ret(c, 67)
    c.label("s7")
    c.op(OP_ALOAD_1).checkcast("[S").op(OP_POP)

    # long[]
    c.iconst(4).u1(OP_NEWARRAY, T_LONG).op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).op(OP_ARRAYLENGTH).iconst(4).branch(OP_IF_ICMPEQ, "j0")
    fail_ret(c, 70)
    c.label("j0")
    c.op(OP_ALOAD_2).iconst(0).op(OP_LALOAD).op(OP_LCONST_0).op(OP_LCMP).branch(OP_IFEQ, "j1")
    fail_ret(c, 71)
    c.label("j1")
    c.op(OP_ALOAD_2).iconst(0).ldc_long(0x1122334455667788).op(OP_LASTORE)
    c.op(OP_ALOAD_2).iconst(1).ldc_long(-1).op(OP_LASTORE)
    c.op(OP_ALOAD_2).iconst(2).ldc_long(-0x8000000000000000).op(OP_LASTORE)
    c.op(OP_ALOAD_2).iconst(3).ldc_long(0x7FFFFFFFFFFFFFFF).op(OP_LASTORE)
    c.op(OP_ALOAD_2).iconst(0).op(OP_LALOAD).ldc_long(0x1122334455667788).op(OP_LCMP).branch(OP_IFEQ, "j2")
    fail_ret(c, 72)
    c.label("j2")
    c.op(OP_ALOAD_2).iconst(1).op(OP_LALOAD).ldc_long(-1).op(OP_LCMP).branch(OP_IFEQ, "j3")
    fail_ret(c, 73)
    c.label("j3")
    c.op(OP_ALOAD_2).iconst(2).op(OP_LALOAD).ldc_long(-0x8000000000000000).op(OP_LCMP).branch(OP_IFEQ, "j4")
    fail_ret(c, 74)
    c.label("j4")
    c.op(OP_ALOAD_2).iconst(3).op(OP_LALOAD).ldc_long(0x7FFFFFFFFFFFFFFF).op(OP_LCMP).branch(OP_IFEQ, "j5")
    fail_ret(c, 75)
    c.label("j5")
    c.op(OP_ALOAD_2).instanceof("[J").branch(OP_IFNE, "j6")
    fail_ret(c, 76)
    c.label("j6")
    c.op(OP_ALOAD_2).instanceof("java/lang/Object").branch(OP_IFNE, "j7")
    fail_ret(c, 77)
    c.label("j7")
    c.op(OP_ALOAD_2).instanceof("[I").branch(OP_IFEQ, "j8")
    fail_ret(c, 78)
    c.label("j8")
    c.op(OP_ALOAD_2).checkcast("[J").op(OP_POP)

    # Zero-length primitive arrays
    c.iconst(0).u1(OP_NEWARRAY, T_CHAR).op(OP_ARRAYLENGTH).branch(OP_IFEQ, "z1")
    fail_ret(c, 80)
    c.label("z1")
    c.iconst(0).u1(OP_NEWARRAY, T_SHORT).op(OP_ARRAYLENGTH).branch(OP_IFEQ, "z2")
    fail_ret(c, 81)
    c.label("z2")
    c.iconst(0).u1(OP_NEWARRAY, T_LONG).op(OP_ARRAYLENGTH).branch(OP_IFEQ, "ok")
    fail_ret(c, 82)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "primArraysCharShortLongTest", "()I", 8, 3, c)

    # primArrayErrorsCaught()I -> bitmask 511
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)

    def pcatch(name: str, emit_try, exc: str, bit: int) -> None:
        c.label(f"t_{name}")
        emit_try()
        c.label(f"e_{name}")
        c.branch(OP_GOTO, f"a_{name}")
        c.label(f"h_{name}")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).iconst(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"a_{name}")
        c.catch(f"t_{name}", f"e_{name}", f"h_{name}", exc)

    pcatch("c_npe", lambda: c.op(OP_ACONST_NULL).iconst(0).op(OP_CALOAD).op(OP_POP),
           "java/lang/NullPointerException", 1)
    pcatch("c_oob", lambda: c.iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(2).op(OP_CALOAD).op(OP_POP),
           "java/lang/ArrayIndexOutOfBoundsException", 2)
    pcatch("c_neg", lambda: c.iconst(-1).u1(OP_NEWARRAY, T_CHAR).op(OP_POP),
           "java/lang/NegativeArraySizeException", 4)
    pcatch("s_npe", lambda: c.op(OP_ACONST_NULL).iconst(0).op(OP_SALOAD).op(OP_POP),
           "java/lang/NullPointerException", 8)
    pcatch("s_oob", lambda: c.iconst(2).u1(OP_NEWARRAY, T_SHORT).iconst(-1).op(OP_SALOAD).op(OP_POP),
           "java/lang/ArrayIndexOutOfBoundsException", 16)
    pcatch("s_neg", lambda: c.iconst(-2).u1(OP_NEWARRAY, T_SHORT).op(OP_POP),
           "java/lang/NegativeArraySizeException", 32)
    pcatch("l_npe", lambda: c.op(OP_ACONST_NULL).iconst(0).op(OP_LALOAD).op(OP_POP2),
           "java/lang/NullPointerException", 64)
    pcatch("l_oob", lambda: c.iconst(1).u1(OP_NEWARRAY, T_LONG).iconst(1).op(OP_LALOAD).op(OP_POP2),
           "java/lang/ArrayIndexOutOfBoundsException", 128)
    pcatch("cce", lambda: c.iconst(1).u1(OP_NEWARRAY, T_CHAR).checkcast("[S").op(OP_POP),
           "java/lang/ClassCastException", 256)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "primArrayErrorsCaught", "()I", 6, 1, c)

    # primArraysGcStress(I)I -> allocates [C, [S, [J per iteration; returns sum(1..iters)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)   # sum = 0
    c.iconst(1).op(OP_ISTORE_2)   # i = 1
    c.label("loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "done")
    # char[16]
    c.iconst(16).u1(OP_NEWARRAY, T_CHAR).op(OP_DUP).iconst(0).op(OP_ILOAD_2).op(OP_CASTORE)
    c.iconst(0).op(OP_CALOAD).op(OP_ILOAD_1).op(OP_IADD).op(OP_ISTORE_1)
    # short[16]
    c.iconst(16).u1(OP_NEWARRAY, T_SHORT).op(OP_DUP).iconst(0).op(OP_ILOAD_2).op(OP_SASTORE)
    c.iconst(0).op(OP_SALOAD).op(OP_POP)
    # long[8]
    c.iconst(8).u1(OP_NEWARRAY, T_LONG).op(OP_DUP).iconst(0).op(OP_ILOAD_2).op(OP_I2L).op(OP_LASTORE)
    c.iconst(0).op(OP_LALOAD).op(OP_POP2)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "primArraysGcStress", "(I)I", 6, 3, c)

    # copyOfGcStress(I)I -> src is ONLY on operand stack across Arrays.copyOf allocation
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)   # sum = 0
    c.iconst(1).op(OP_ISTORE_2)   # i = 1
    c.label("loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "done")
    c.iconst(6).u1(OP_NEWARRAY, T_INT)
    c.op(OP_DUP).iconst(0).op(OP_ILOAD_2).op(OP_IASTORE)
    c.iconst(12)
    c.invokestatic("java/util/Arrays", "copyOf", "([II)[I")
    c.iconst(0).op(OP_IALOAD)
    c.op(OP_ILOAD_1).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfGcStress", "(I)I", 6, 3, c)

    return cb.build()


def build_wave6_malformed_ops() -> bytes:
    """Malformed bytecode & ambient denial checks for Wave 6."""
    cb = ClassBuilder("Wave6BadOps")

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).iconst(0).op(OP_CALOAD).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "caloadOnIntArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(0).op(OP_SALOAD).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "saloadOnCharArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).iconst(0).op(OP_LALOAD).op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "laloadOnIntArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_SHORT).iconst(0).iconst(1).op(OP_CASTORE).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "castoreOnShortArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).iconst(0).iconst(1).op(OP_SASTORE).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sastoreOnLongArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).iconst(0).iconst(1).op(OP_LASTORE).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "lastoreWithInt", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(4)
    c.invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfIntOnByteArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).iconst(4)
    c.invokestatic("java/util/Arrays", "copyOf", "([BI)[B").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfByteOnBoolArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).iconst(1)
    c.invokestatic("java/util/Arrays", "fill", "([BI)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "fillByteOnBoolArray", "()V", 4, 0, c)

    # Verify java/lang/System.arraycopy remains strictly denied with SecurityException
    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).iconst(0)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).iconst(0).iconst(2)
    c.invokestatic("java/lang/System", "arraycopy", "(Ljava/lang/Object;ILjava/lang/Object;II)V")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "systemArraycopyDenied", "()V", 6, 0, c)

    return cb.build()


def build_wave7_test() -> bytes:
    """Wave 7: Arrays.copyOf([C/[S/[J), Arrays.equals([I/[B), String.compareTo/trim, Integer.parseInt."""
    cb = ClassBuilder("Wave7Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def emit_mutf8_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch)
            c.invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    # 1. arraysCopyOfExtraTest()I -> returns 1
    c = CodeBuilder(cb)
    # char[] copyOf: shrink, same, extend (zero-fill), empty, unsigned values, independence
    c.iconst(4).u1(OP_NEWARRAY, T_CHAR).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(0x0000).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(1).ldc_int(0x00E9).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(2).ldc_int(0x4E2D).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(3).ldc_int(0xFFFF).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(2).invokestatic("java/util/Arrays", "copyOf", "([CI)[C").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "cc0")
    fail_ret(c, 10)
    c.label("cc0")
    c.op(OP_ALOAD_1).iconst(0).op(OP_CALOAD).branch(OP_IFEQ, "cc1")
    fail_ret(c, 11)
    c.label("cc1")
    c.op(OP_ALOAD_1).iconst(1).op(OP_CALOAD).ldc_int(0x00E9).branch(OP_IF_ICMPEQ, "cc2")
    fail_ret(c, 12)
    c.label("cc2")
    # Extend char[] to 6 (indices 4, 5 must be 0)
    c.op(OP_ALOAD_0).iconst(6).invokestatic("java/util/Arrays", "copyOf", "([CI)[C").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(6).branch(OP_IF_ICMPEQ, "cc3")
    fail_ret(c, 13)
    c.label("cc3")
    c.op(OP_ALOAD_1).iconst(3).op(OP_CALOAD).ldc_int(0xFFFF).branch(OP_IF_ICMPEQ, "cc4")
    fail_ret(c, 14)
    c.label("cc4")
    c.op(OP_ALOAD_1).iconst(4).op(OP_CALOAD).op(OP_ALOAD_1).iconst(5).op(OP_CALOAD).op(OP_IOR).branch(OP_IFEQ, "cc5")
    fail_ret(c, 15)
    c.label("cc5")
    # Mutation independence
    c.op(OP_ALOAD_1).iconst(1).iconst(0x41).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_CALOAD).ldc_int(0x00E9).branch(OP_IF_ICMPEQ, "cc6")
    fail_ret(c, 16)
    c.label("cc6")
    # Same-len & empty char[]
    c.op(OP_ALOAD_0).iconst(4).invokestatic("java/util/Arrays", "copyOf", "([CI)[C").op(OP_ARRAYLENGTH).iconst(4).branch(OP_IF_ICMPEQ, "cc7")
    fail_ret(c, 17)
    c.label("cc7")
    c.op(OP_ALOAD_0).iconst(0).invokestatic("java/util/Arrays", "copyOf", "([CI)[C").op(OP_ARRAYLENGTH).branch(OP_IFEQ, "cc8")
    fail_ret(c, 18)
    c.label("cc8")
    c.iconst(0).u1(OP_NEWARRAY, T_CHAR).iconst(3).invokestatic("java/util/Arrays", "copyOf", "([CI)[C").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(3).branch(OP_IF_ICMPEQ, "cc9")
    fail_ret(c, 19)
    c.label("cc9")
    c.op(OP_ALOAD_1).iconst(2).op(OP_CALOAD).branch(OP_IFEQ, "cs_start")
    fail_ret(c, 20)

    # short[] copyOf
    c.label("cs_start")
    c.iconst(3).u1(OP_NEWARRAY, T_SHORT).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_int(-32768).op(OP_SASTORE)
    c.op(OP_ALOAD_0).iconst(1).ldc_int(32767).op(OP_SASTORE)
    c.op(OP_ALOAD_0).iconst(2).iconst(-1).op(OP_SASTORE)
    c.op(OP_ALOAD_0).iconst(2).invokestatic("java/util/Arrays", "copyOf", "([SI)[S").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "cs0")
    fail_ret(c, 30)
    c.label("cs0")
    c.op(OP_ALOAD_1).iconst(0).op(OP_SALOAD).ldc_int(-32768).branch(OP_IF_ICMPEQ, "cs1")
    fail_ret(c, 31)
    c.label("cs1")
    c.op(OP_ALOAD_0).iconst(5).invokestatic("java/util/Arrays", "copyOf", "([SI)[S").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(2).op(OP_SALOAD).iconst(-1).branch(OP_IF_ICMPEQ, "cs2")
    fail_ret(c, 32)
    c.label("cs2")
    c.op(OP_ALOAD_1).iconst(3).op(OP_SALOAD).op(OP_ALOAD_1).iconst(4).op(OP_SALOAD).op(OP_IOR).branch(OP_IFEQ, "cs3")
    fail_ret(c, 33)
    c.label("cs3")
    c.op(OP_ALOAD_1).iconst(1).iconst(5).op(OP_SASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_SALOAD).ldc_int(32767).branch(OP_IF_ICMPEQ, "cs4")
    fail_ret(c, 34)
    c.label("cs4")
    c.iconst(0).u1(OP_NEWARRAY, T_SHORT).iconst(2).invokestatic("java/util/Arrays", "copyOf", "([SI)[S").iconst(1).op(OP_SALOAD).branch(OP_IFEQ, "cj_start")
    fail_ret(c, 35)

    # long[] copyOf
    c.label("cj_start")
    c.iconst(3).u1(OP_NEWARRAY, T_LONG).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_long(-0x8000000000000000).op(OP_LASTORE)
    c.op(OP_ALOAD_0).iconst(1).ldc_long(0x7FFFFFFFFFFFFFFF).op(OP_LASTORE)
    c.op(OP_ALOAD_0).iconst(2).ldc_long(0x1122334455667788).op(OP_LASTORE)
    c.op(OP_ALOAD_0).iconst(2).invokestatic("java/util/Arrays", "copyOf", "([JI)[J").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "cj0")
    fail_ret(c, 40)
    c.label("cj0")
    c.op(OP_ALOAD_1).iconst(0).op(OP_LALOAD).ldc_long(-0x8000000000000000).op(OP_LCMP).branch(OP_IFEQ, "cj1")
    fail_ret(c, 41)
    c.label("cj1")
    c.op(OP_ALOAD_0).iconst(5).invokestatic("java/util/Arrays", "copyOf", "([JI)[J").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(2).op(OP_LALOAD).ldc_long(0x1122334455667788).op(OP_LCMP).branch(OP_IFEQ, "cj2")
    fail_ret(c, 42)
    c.label("cj2")
    c.op(OP_ALOAD_1).iconst(3).op(OP_LALOAD).op(OP_LCONST_0).op(OP_LCMP).branch(OP_IFEQ, "cj3")
    fail_ret(c, 43)
    c.label("cj3")
    c.op(OP_ALOAD_1).iconst(4).op(OP_LALOAD).op(OP_LCONST_0).op(OP_LCMP).branch(OP_IFEQ, "cj4")
    fail_ret(c, 44)
    c.label("cj4")
    c.op(OP_ALOAD_1).iconst(1).ldc_long(99).op(OP_LASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_LALOAD).ldc_long(0x7FFFFFFFFFFFFFFF).op(OP_LCMP).branch(OP_IFEQ, "cj5")
    fail_ret(c, 45)
    c.label("cj5")
    c.iconst(0).u1(OP_NEWARRAY, T_LONG).iconst(2).invokestatic("java/util/Arrays", "copyOf", "([JI)[J").iconst(1).op(OP_LALOAD).op(OP_LCONST_0).op(OP_LCMP).branch(OP_IFEQ, "ok")
    fail_ret(c, 46)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysCopyOfExtraTest", "()I", 8, 2, c)

    # 2. arraysEqualsTest()I -> returns 1
    c = CodeBuilder(cb)
    # int[] equals
    c.op(OP_ACONST_NULL).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([I[I)Z").branch(OP_IFNE, "ei0")
    fail_ret(c, 10)
    c.label("ei0")
    c.iconst(2).u1(OP_NEWARRAY, T_INT).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_int(-2147483648).op(OP_IASTORE)
    c.op(OP_ALOAD_0).iconst(1).ldc_int(2147483647).op(OP_IASTORE)
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([I[I)Z").branch(OP_IFEQ, "ei1")
    fail_ret(c, 11)
    c.label("ei1")
    c.op(OP_ACONST_NULL).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([I[I)Z").branch(OP_IFEQ, "ei2")
    fail_ret(c, 12)
    c.label("ei2")
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([I[I)Z").branch(OP_IFNE, "ei3")
    fail_ret(c, 13)
    c.label("ei3")
    c.op(OP_ALOAD_0).iconst(2).invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([I[I)Z").branch(OP_IFNE, "ei4")
    fail_ret(c, 14)
    c.label("ei4")
    c.op(OP_ALOAD_1).iconst(1).ldc_int(2147483646).op(OP_IASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([I[I)Z").branch(OP_IFEQ, "ei5")
    fail_ret(c, 15)
    c.label("ei5")
    c.op(OP_ALOAD_0).iconst(3).invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([I[I)Z").branch(OP_IFEQ, "ei6")
    fail_ret(c, 16)
    c.label("ei6")
    c.iconst(0).u1(OP_NEWARRAY, T_INT).iconst(0).u1(OP_NEWARRAY, T_INT).invokestatic("java/util/Arrays", "equals", "([I[I)Z").branch(OP_IFNE, "ei7")
    fail_ret(c, 17)
    c.label("ei7")
    c.iconst(0).u1(OP_NEWARRAY, T_INT).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([I[I)Z").branch(OP_IFEQ, "eb_start")
    fail_ret(c, 18)

    # byte[] equals
    c.label("eb_start")
    c.op(OP_ACONST_NULL).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([B[B)Z").branch(OP_IFNE, "eb0")
    fail_ret(c, 20)
    c.label("eb0")
    c.iconst(3).u1(OP_NEWARRAY, T_BYTE).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(-128).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(1).iconst(127).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(2).iconst(-1).op(OP_BASTORE)
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([B[B)Z").branch(OP_IFEQ, "eb1")
    fail_ret(c, 21)
    c.label("eb1")
    c.op(OP_ACONST_NULL).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([B[B)Z").branch(OP_IFEQ, "eb2")
    fail_ret(c, 22)
    c.label("eb2")
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([B[B)Z").branch(OP_IFNE, "eb3")
    fail_ret(c, 23)
    c.label("eb3")
    c.op(OP_ALOAD_0).iconst(3).invokestatic("java/util/Arrays", "copyOf", "([BI)[B").op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([B[B)Z").branch(OP_IFNE, "eb4")
    fail_ret(c, 24)
    c.label("eb4")
    c.op(OP_ALOAD_1).iconst(0).iconst(0).op(OP_BASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([B[B)Z").branch(OP_IFEQ, "eb5")
    fail_ret(c, 25)
    c.label("eb5")
    c.op(OP_ALOAD_0).iconst(2).invokestatic("java/util/Arrays", "copyOf", "([BI)[B").op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([B[B)Z").branch(OP_IFEQ, "eb6")
    fail_ret(c, 26)
    c.label("eb6")
    c.iconst(0).u1(OP_NEWARRAY, T_BYTE).iconst(0).u1(OP_NEWARRAY, T_BYTE).invokestatic("java/util/Arrays", "equals", "([B[B)Z").branch(OP_IFNE, "ok")
    fail_ret(c, 27)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysEqualsTest", "()I", 6, 2, c)

    # 3. arraysExtraErrorsCaught()I -> bitmask 63
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)

    def catch_bit(name: str, emit_try, exc: str, bit: int) -> None:
        c.label(f"t_{name}")
        emit_try()
        c.label(f"e_{name}")
        c.branch(OP_GOTO, f"a_{name}")
        c.label(f"h_{name}")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"a_{name}")
        c.catch(f"t_{name}", f"e_{name}", f"h_{name}", exc)

    catch_bit("cc_npe", lambda: c.op(OP_ACONST_NULL).iconst(2)
              .invokestatic("java/util/Arrays", "copyOf", "([CI)[C").op(OP_POP),
              "java/lang/NullPointerException", 1)
    catch_bit("cc_neg", lambda: c.iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(-1)
              .invokestatic("java/util/Arrays", "copyOf", "([CI)[C").op(OP_POP),
              "java/lang/NegativeArraySizeException", 2)
    catch_bit("cs_npe", lambda: c.op(OP_ACONST_NULL).iconst(2)
              .invokestatic("java/util/Arrays", "copyOf", "([SI)[S").op(OP_POP),
              "java/lang/NullPointerException", 4)
    catch_bit("cs_neg", lambda: c.iconst(2).u1(OP_NEWARRAY, T_SHORT).iconst(-1)
              .invokestatic("java/util/Arrays", "copyOf", "([SI)[S").op(OP_POP),
              "java/lang/NegativeArraySizeException", 8)
    catch_bit("cj_npe", lambda: c.op(OP_ACONST_NULL).iconst(2)
              .invokestatic("java/util/Arrays", "copyOf", "([JI)[J").op(OP_POP),
              "java/lang/NullPointerException", 16)
    catch_bit("cj_neg", lambda: c.iconst(2).u1(OP_NEWARRAY, T_LONG).iconst(-1)
              .invokestatic("java/util/Arrays", "copyOf", "([JI)[J").op(OP_POP),
              "java/lang/NegativeArraySizeException", 32)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysExtraErrorsCaught", "()I", 6, 1, c)

    # 4. stringCompareToTest()I -> returns 1
    c = CodeBuilder(cb)
    def cmp_eq(emit_a, emit_b, expected: int, idx: int) -> None:
        emit_a()
        emit_b()
        c.invokevirtual("java/lang/String", "compareTo", "(Ljava/lang/String;)I")
        c.ldc_int(expected).branch(OP_IF_ICMPEQ, f"cm_{idx}")
        fail_ret(c, 10 + idx)
        c.label(f"cm_{idx}")

    cmp_eq(lambda: c.ldc_str(""), lambda: c.ldc_str(""), 0, 0)
    cmp_eq(lambda: c.ldc_str("abc"), lambda: c.ldc_str("abc"), 0, 1)
    cmp_eq(lambda: c.ldc_str("abc"), lambda: c.ldc_str("ab"), 1, 2)
    cmp_eq(lambda: c.ldc_str("ab"), lambda: c.ldc_str("abc"), -1, 3)
    cmp_eq(lambda: c.ldc_str("ab"), lambda: c.ldc_str("abcde"), -3, 4)
    cmp_eq(lambda: c.ldc_str("abcde"), lambda: c.ldc_str("ab"), 3, 5)
    cmp_eq(lambda: c.ldc_str("abc"), lambda: c.ldc_str("abd"), -1, 6)
    cmp_eq(lambda: c.ldc_str("abd"), lambda: c.ldc_str("abc"), 1, 7)
    cmp_eq(lambda: c.ldc_str("A"), lambda: c.ldc_str("a"), -32, 8)
    # Multi-byte MUTF-8 order: \u0000 (0xC0 0x80) MUST sort below 'a' (0x61)
    cmp_eq(lambda: emit_mutf8_chars(c, [0]), lambda: c.ldc_str("a"), -97, 9)
    cmp_eq(lambda: c.ldc_str("a"), lambda: emit_mutf8_chars(c, [0]), 97, 10)
    cmp_eq(lambda: c.ldc_str("\u00e9"), lambda: c.ldc_str("z"), 0x00E9 - 0x007A, 11)
    cmp_eq(lambda: c.ldc_str("\u00e9"), lambda: c.ldc_str("\u4e2d"), 0x00E9 - 0x4E2D, 12)
    cmp_eq(lambda: c.ldc_str("\u00e9\u4e2d"), lambda: c.ldc_str("\u00e9"), 1, 13)
    cmp_eq(lambda: emit_mutf8_chars(c, [0, 0x00E9]), lambda: emit_mutf8_chars(c, [0, 0x00EA]), -1, 14)
    cmp_eq(lambda: emit_mutf8_chars(c, [0xFFFF]), lambda: emit_mutf8_chars(c, [0x0080]), 0xFFFF - 0x0080, 15)
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringCompareToTest", "()I", 6, 0, c)

    # 5. stringTrimTest()I -> returns 1
    c = CodeBuilder(cb)
    # Empty and clean strings return `this` (same reference)
    c.ldc_str("").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;").op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "tr0")
    fail_ret(c, 10)
    c.label("tr0")
    c.ldc_str("abc").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;").op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "tr1")
    fail_ret(c, 11)
    c.label("tr1")
    # ASCII whitespace / control chars <= 0x20
    c.ldc_str("   abc  ").invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;")
    c.ldc_str("abc").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "tr2")
    fail_ret(c, 12)
    c.label("tr2")
    c.ldc_str("\t\n\r \x1f hello world \x20\r\n\t").invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;")
    c.ldc_str("hello world").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "tr3")
    fail_ret(c, 13)
    c.label("tr3")
    c.ldc_str("   \t\n\r  ").invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "length", "()I").branch(OP_IFEQ, "tr4")
    fail_ret(c, 14)
    c.label("tr4")
    # Multi-byte MUTF-8 + \u0000 (0xC0 0x80 <= 0x20, trimmed) vs \u00A0 (> 0x20, NOT trimmed)
    emit_mutf8_chars(c, [0, 0x20, 0x00E9, 0x09, 0x4E2D, 0])
    c.invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;")
    c.ldc_str("\u00e9\t\u4e2d").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "tr5")
    fail_ret(c, 15)
    c.label("tr5")
    emit_mutf8_chars(c, [0, 0x20, 0x00A0, ord('x'), 0x00A0, 0x20, 0])
    c.invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;")
    c.ldc_str("\u00a0x\u00a0").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "tr6")
    fail_ret(c, 16)
    c.label("tr6")
    emit_mutf8_chars(c, [0, 1, 0x1F, 0x20])
    c.invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "length", "()I").branch(OP_IFEQ, "tr7")
    fail_ret(c, 17)
    c.label("tr7")
    c.ldc_str("\u00a0hi\u00a0").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;").op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "tr8")
    fail_ret(c, 18)
    c.label("tr8")
    c.ldc_str("\u3000ok\u3000").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;").op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "ok")
    fail_ret(c, 19)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringTrimTest", "()I", 6, 1, c)

    # 6. stringErrorsCaught()I -> bitmask 3
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    catch_bit("cmp_npe", lambda: c.ldc_str("abc").op(OP_ACONST_NULL)
              .invokevirtual("java/lang/String", "compareTo", "(Ljava/lang/String;)I").op(OP_POP),
              "java/lang/NullPointerException", 1)
    catch_bit("trim_npe", lambda: c.op(OP_ACONST_NULL)
              .invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;").op(OP_POP),
              "java/lang/NullPointerException", 2)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringErrorsCaught", "()I", 4, 1, c)

    # 7. integerParseIntTest()I -> returns 1
    c = CodeBuilder(cb)
    cases = [
        ("0", 0),
        ("-0", 0),
        ("+0", 0),
        ("42", 42),
        ("+42", 42),
        ("-42", -42),
        ("0000000000000042", 42),
        ("-0000000000000042", -42),
        ("2147483647", 2147483647),
        ("+2147483647", 2147483647),
        ("-2147483648", -2147483648),
    ]
    for i, (text, expected) in enumerate(cases):
        c.ldc_str(text).invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;)I")
        c.ldc_int(expected).branch(OP_IF_ICMPEQ, f"pi_{i}")
        fail_ret(c, 10 + i)
        c.label(f"pi_{i}")
    # Round-trip with String.valueOf(INT32_MIN) and String.valueOf(INT32_MAX)
    c.ldc_int(-2147483648).invokestatic("java/lang/String", "valueOf", "(I)Ljava/lang/String;")
    c.invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;)I")
    c.ldc_int(-2147483648).branch(OP_IF_ICMPEQ, "pi_rt0")
    fail_ret(c, 30)
    c.label("pi_rt0")
    c.ldc_int(2147483647).invokestatic("java/lang/String", "valueOf", "(I)Ljava/lang/String;")
    c.invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;)I")
    c.ldc_int(2147483647).branch(OP_IF_ICMPEQ, "ok")
    fail_ret(c, 31)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "integerParseIntTest", "()I", 4, 0, c)

    # 8. integerParseIntErrorsCaught()I -> bitmask 65535
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    bad_inputs = [
        ("null", lambda: c.op(OP_ACONST_NULL), "java/lang/NumberFormatException", 1 << 0),
        ("empty", lambda: c.ldc_str(""), "java/lang/NumberFormatException", 1 << 1),
        ("plus", lambda: c.ldc_str("+"), "java/lang/NumberFormatException", 1 << 2),
        ("minus", lambda: c.ldc_str("-"), "java/lang/NumberFormatException", 1 << 3),
        ("maxp1", lambda: c.ldc_str("2147483648"), "java/lang/NumberFormatException", 1 << 4),
        ("minm1", lambda: c.ldc_str("-2147483649"), "java/lang/NumberFormatException", 1 << 5),
        ("lws", lambda: c.ldc_str(" 1"), "java/lang/NumberFormatException", 1 << 6),
        ("tws", lambda: c.ldc_str("1 "), "java/lang/NumberFormatException", 1 << 7),
        ("alpha", lambda: c.ldc_str("12a"), "java/lang/NumberFormatException", 1 << 8),
        ("pp1", lambda: c.ldc_str("++1"), "java/lang/NumberFormatException", 1 << 9),
        ("mm1", lambda: c.ldc_str("--1"), "java/lang/NumberFormatException", 1 << 10),
        ("bigpos", lambda: c.ldc_str("999999999999"), "java/lang/NumberFormatException", 1 << 11),
        ("bigneg", lambda: c.ldc_str("-999999999999"), "java/lang/NumberFormatException", 1 << 12),
        ("nonascii", lambda: c.ldc_str("\u00e9"), "java/lang/NumberFormatException", 1 << 13),
        ("nul", lambda: emit_mutf8_chars(c, [0]), "java/lang/IllegalArgumentException", 1 << 14),
        ("uscore", lambda: c.ldc_str("1_0"), "java/lang/RuntimeException", 1 << 15),
    ]
    for name, push_arg, exc, bit in bad_inputs:
        def _emit(pa=push_arg) -> None:
            pa()
            c.invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;)I").op(OP_POP)
        catch_bit(name, _emit, exc, bit)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "integerParseIntErrorsCaught", "()I", 6, 1, c)

    # 9. wave7GcStress(I)I -> keeps src ONLY on operand stack across copyOf([C/[S/[J) & trim()
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)   # sum = 0
    c.iconst(1).op(OP_ISTORE_2)   # i = 1
    c.label("loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "done")
    # char[] copyOf with src only on operand stack
    c.iconst(8).u1(OP_NEWARRAY, T_CHAR)
    c.op(OP_DUP).iconst(0).op(OP_ILOAD_2).op(OP_CASTORE)
    c.iconst(16).invokestatic("java/util/Arrays", "copyOf", "([CI)[C")
    c.iconst(0).op(OP_CALOAD).op(OP_POP)
    # short[] copyOf with src only on operand stack
    c.iconst(8).u1(OP_NEWARRAY, T_SHORT)
    c.op(OP_DUP).iconst(0).op(OP_ILOAD_2).op(OP_SASTORE)
    c.iconst(16).invokestatic("java/util/Arrays", "copyOf", "([SI)[S")
    c.iconst(0).op(OP_SALOAD).op(OP_POP)
    # long[] copyOf with src only on operand stack
    c.iconst(4).u1(OP_NEWARRAY, T_LONG)
    c.op(OP_DUP).iconst(0).op(OP_ILOAD_2).op(OP_I2L).op(OP_LASTORE)
    c.iconst(8).invokestatic("java/util/Arrays", "copyOf", "([JI)[J")
    c.iconst(0).op(OP_LALOAD).op(OP_POP2)
    # trim() + parseInt() with padded string only on operand stack
    c.new("java/lang/StringBuilder").op(OP_DUP)
    c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("  ").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ILOAD_2).invokevirtual("java/lang/StringBuilder", "append", "(I)Ljava/lang/StringBuilder;")
    c.ldc_str("\t ").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "trim", "()Ljava/lang/String;")
    c.invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;)I")
    c.op(OP_ILOAD_1).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave7GcStress", "(I)I", 8, 3, c)

    return cb.build()


def build_wave7_malformed_ops() -> bytes:
    """Malformed operand type checks for Wave 7 built-in helpers."""
    cb = ClassBuilder("Wave7BadOps")

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_SHORT).iconst(4)
    c.invokestatic("java/util/Arrays", "copyOf", "([CI)[C").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfCharOnShortArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(4)
    c.invokestatic("java/util/Arrays", "copyOf", "([SI)[S").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfShortOnCharArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).iconst(4)
    c.invokestatic("java/util/Arrays", "copyOf", "([JI)[J").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfLongOnIntArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(2).u1(OP_NEWARRAY, T_BYTE)
    c.invokestatic("java/util/Arrays", "equals", "([I[I)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "equalsIntOnByteArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).iconst(2).u1(OP_NEWARRAY, T_BOOLEAN)
    c.invokestatic("java/util/Arrays", "equals", "([B[B)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "equalsByteOnBoolArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).iconst(2).u1(OP_NEWARRAY, T_BOOLEAN)
    c.invokestatic("java/util/Arrays", "equals", "([B[B)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "equalsByteOnOneNullOneBool", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/String", "compareTo", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "compareToWithObject", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "parseIntWithObject", "()V", 4, 0, c)

    return cb.build()


def build_wave8_test() -> bytes:
    """Wave 8: Arrays.equals/fill([C/[S/[J), Long.parseLong, String.replace/toUpperCase/toLowerCase."""
    cb = ClassBuilder("Wave8Test")
    INT64_MIN = -9223372036854775808
    INT64_MAX = 9223372036854775807

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def emit_mutf8_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def catch_bit(c: CodeBuilder, name: str, emit_body, exc_cls: str, bit: int) -> None:
        s_lbl = f"{name}_s"
        e_lbl = f"{name}_e"
        h_lbl = f"{name}_h"
        d_lbl = f"{name}_d"
        c.label(s_lbl)
        emit_body()
        c.label(e_lbl)
        c.branch(OP_GOTO, d_lbl)
        c.label(h_lbl)
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(d_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, exc_cls)

    # 1. arraysEqualsExtraTest()I -> returns 1
    c = CodeBuilder(cb)
    # char[]
    c.op(OP_ACONST_NULL).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([C[C)Z").branch(OP_IFNE, "ec1")
    fail_ret(c, 10)
    c.label("ec1")
    c.iconst(0).u1(OP_NEWARRAY, T_CHAR).iconst(0).u1(OP_NEWARRAY, T_CHAR)
    c.invokestatic("java/util/Arrays", "equals", "([C[C)Z").branch(OP_IFNE, "ec2")
    fail_ret(c, 11)
    c.label("ec2")
    c.iconst(2).u1(OP_NEWARRAY, T_CHAR).op(OP_DUP).iconst(0).ldc_int(0x0041).op(OP_CASTORE)
    c.op(OP_DUP).iconst(1).ldc_int(0x4E2D).op(OP_CASTORE).op(OP_ASTORE_0)
    c.iconst(2).u1(OP_NEWARRAY, T_CHAR).op(OP_DUP).iconst(0).ldc_int(0x0041).op(OP_CASTORE)
    c.op(OP_DUP).iconst(1).ldc_int(0x4E2D).op(OP_CASTORE).op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([C[C)Z").branch(OP_IFNE, "ec3")
    fail_ret(c, 12)
    c.label("ec3")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([C[C)Z").branch(OP_IFNE, "ec4")
    fail_ret(c, 13)
    c.label("ec4")
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([C[C)Z").branch(OP_IFEQ, "ec5")
    fail_ret(c, 14)
    c.label("ec5")
    c.op(OP_ACONST_NULL).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([C[C)Z").branch(OP_IFEQ, "ec6")
    fail_ret(c, 15)
    c.label("ec6")
    c.op(OP_ALOAD_1).iconst(1).ldc_int(0xFFFF).op(OP_CASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([C[C)Z").branch(OP_IFEQ, "ec7")
    fail_ret(c, 16)
    c.label("ec7")
    c.op(OP_ALOAD_0).iconst(3).u1(OP_NEWARRAY, T_CHAR).invokestatic("java/util/Arrays", "equals", "([C[C)Z").branch(OP_IFEQ, "es0")
    fail_ret(c, 17)
    # short[]
    c.label("es0")
    c.op(OP_ACONST_NULL).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([S[S)Z").branch(OP_IFNE, "es1")
    fail_ret(c, 20)
    c.label("es1")
    c.iconst(0).u1(OP_NEWARRAY, T_SHORT).iconst(0).u1(OP_NEWARRAY, T_SHORT)
    c.invokestatic("java/util/Arrays", "equals", "([S[S)Z").branch(OP_IFNE, "es2")
    fail_ret(c, 21)
    c.label("es2")
    c.iconst(2).u1(OP_NEWARRAY, T_SHORT).op(OP_DUP).iconst(0).ldc_int(-32768).op(OP_SASTORE)
    c.op(OP_DUP).iconst(1).ldc_int(32767).op(OP_SASTORE).op(OP_ASTORE_0)
    c.iconst(2).u1(OP_NEWARRAY, T_SHORT).op(OP_DUP).iconst(0).ldc_int(-32768).op(OP_SASTORE)
    c.op(OP_DUP).iconst(1).ldc_int(32767).op(OP_SASTORE).op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([S[S)Z").branch(OP_IFNE, "es3")
    fail_ret(c, 22)
    c.label("es3")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([S[S)Z").branch(OP_IFNE, "es4")
    fail_ret(c, 23)
    c.label("es4")
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([S[S)Z").branch(OP_IFEQ, "es5")
    fail_ret(c, 24)
    c.label("es5")
    c.op(OP_ACONST_NULL).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([S[S)Z").branch(OP_IFEQ, "es6")
    fail_ret(c, 25)
    c.label("es6")
    c.op(OP_ALOAD_1).iconst(1).iconst(-1).op(OP_SASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([S[S)Z").branch(OP_IFEQ, "es7")
    fail_ret(c, 26)
    c.label("es7")
    c.op(OP_ALOAD_0).iconst(1).u1(OP_NEWARRAY, T_SHORT).invokestatic("java/util/Arrays", "equals", "([S[S)Z").branch(OP_IFEQ, "el0")
    fail_ret(c, 27)
    # long[]
    c.label("el0")
    c.op(OP_ACONST_NULL).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([J[J)Z").branch(OP_IFNE, "el1")
    fail_ret(c, 30)
    c.label("el1")
    c.iconst(0).u1(OP_NEWARRAY, T_LONG).iconst(0).u1(OP_NEWARRAY, T_LONG)
    c.invokestatic("java/util/Arrays", "equals", "([J[J)Z").branch(OP_IFNE, "el2")
    fail_ret(c, 31)
    c.label("el2")
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).op(OP_DUP).iconst(0).ldc_long(INT64_MIN).op(OP_LASTORE)
    c.op(OP_DUP).iconst(1).ldc_long(INT64_MAX).op(OP_LASTORE).op(OP_ASTORE_0)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).op(OP_DUP).iconst(0).ldc_long(INT64_MIN).op(OP_LASTORE)
    c.op(OP_DUP).iconst(1).ldc_long(INT64_MAX).op(OP_LASTORE).op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([J[J)Z").branch(OP_IFNE, "el3")
    fail_ret(c, 32)
    c.label("el3")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([J[J)Z").branch(OP_IFNE, "el4")
    fail_ret(c, 33)
    c.label("el4")
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([J[J)Z").branch(OP_IFEQ, "el5")
    fail_ret(c, 34)
    c.label("el5")
    c.op(OP_ACONST_NULL).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([J[J)Z").branch(OP_IFEQ, "el6")
    fail_ret(c, 35)
    c.label("el6")
    c.op(OP_ALOAD_1).iconst(1).ldc_long(INT64_MAX - 1).op(OP_LASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([J[J)Z").branch(OP_IFEQ, "el7")
    fail_ret(c, 36)
    c.label("el7")
    c.op(OP_ALOAD_0).iconst(4).u1(OP_NEWARRAY, T_LONG).invokestatic("java/util/Arrays", "equals", "([J[J)Z").branch(OP_IFEQ, "ok")
    fail_ret(c, 37)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysEqualsExtraTest", "()I", 6, 2, c)

    # 2. arraysFillExtraTest()I -> returns 1
    c = CodeBuilder(cb)
    # char[]
    c.iconst(3).u1(OP_NEWARRAY, T_CHAR).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_int(0x4E2D).invokestatic("java/util/Arrays", "fill", "([CC)V")
    c.op(OP_ALOAD_0).iconst(0).op(OP_CALOAD).ldc_int(0x4E2D).branch(OP_IF_ICMPEQ, "fc1")
    fail_ret(c, 10)
    c.label("fc1")
    c.op(OP_ALOAD_0).iconst(2).op(OP_CALOAD).ldc_int(0x4E2D).branch(OP_IF_ICMPEQ, "fc2")
    fail_ret(c, 11)
    c.label("fc2")
    c.op(OP_ALOAD_0).ldc_int(0x1FFFF).invokestatic("java/util/Arrays", "fill", "([CC)V")
    c.op(OP_ALOAD_0).iconst(1).op(OP_CALOAD).ldc_int(0xFFFF).branch(OP_IF_ICMPEQ, "fc3")
    fail_ret(c, 12)
    c.label("fc3")
    c.iconst(0).u1(OP_NEWARRAY, T_CHAR).ldc_int(ord('Z')).invokestatic("java/util/Arrays", "fill", "([CC)V")
    # short[]
    c.iconst(3).u1(OP_NEWARRAY, T_SHORT).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_int(-12345).invokestatic("java/util/Arrays", "fill", "([SS)V")
    c.op(OP_ALOAD_0).iconst(0).op(OP_SALOAD).ldc_int(-12345).branch(OP_IF_ICMPEQ, "fs1")
    fail_ret(c, 20)
    c.label("fs1")
    c.op(OP_ALOAD_0).iconst(2).op(OP_SALOAD).ldc_int(-12345).branch(OP_IF_ICMPEQ, "fs2")
    fail_ret(c, 21)
    c.label("fs2")
    c.op(OP_ALOAD_0).ldc_int(0x1FFFF).invokestatic("java/util/Arrays", "fill", "([SS)V")
    c.op(OP_ALOAD_0).iconst(1).op(OP_SALOAD).iconst(-1).branch(OP_IF_ICMPEQ, "fs3")
    fail_ret(c, 22)
    c.label("fs3")
    c.op(OP_ALOAD_0).ldc_int(0x18000).invokestatic("java/util/Arrays", "fill", "([SS)V")
    c.op(OP_ALOAD_0).iconst(0).op(OP_SALOAD).ldc_int(-32768).branch(OP_IF_ICMPEQ, "fs4")
    fail_ret(c, 23)
    c.label("fs4")
    c.iconst(0).u1(OP_NEWARRAY, T_SHORT).iconst(7).invokestatic("java/util/Arrays", "fill", "([SS)V")
    # long[]
    c.iconst(3).u1(OP_NEWARRAY, T_LONG).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_long(INT64_MIN).invokestatic("java/util/Arrays", "fill", "([JJ)V")
    c.op(OP_ALOAD_0).iconst(0).op(OP_LALOAD).ldc_long(INT64_MIN).op(OP_LCMP).branch(OP_IFEQ, "fl1")
    fail_ret(c, 30)
    c.label("fl1")
    c.op(OP_ALOAD_0).iconst(2).op(OP_LALOAD).ldc_long(INT64_MIN).op(OP_LCMP).branch(OP_IFEQ, "fl2")
    fail_ret(c, 31)
    c.label("fl2")
    c.op(OP_ALOAD_0).ldc_long(INT64_MAX).invokestatic("java/util/Arrays", "fill", "([JJ)V")
    c.op(OP_ALOAD_0).iconst(1).op(OP_LALOAD).ldc_long(INT64_MAX).op(OP_LCMP).branch(OP_IFEQ, "fl3")
    fail_ret(c, 32)
    c.label("fl3")
    c.iconst(0).u1(OP_NEWARRAY, T_LONG).ldc_long(-1).invokestatic("java/util/Arrays", "fill", "([JJ)V")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysFillExtraTest", "()I", 6, 1, c)

    # 3. arraysFillExtraErrorsCaught()I -> bitmask 7
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    catch_bit(c, "fc_npe", lambda: c.op(OP_ACONST_NULL).ldc_int(ord('A'))
              .invokestatic("java/util/Arrays", "fill", "([CC)V"),
              "java/lang/NullPointerException", 1 << 0)
    catch_bit(c, "fs_npe", lambda: c.op(OP_ACONST_NULL).iconst(1)
              .invokestatic("java/util/Arrays", "fill", "([SS)V"),
              "java/lang/NullPointerException", 1 << 1)
    catch_bit(c, "fl_npe", lambda: c.op(OP_ACONST_NULL).ldc_long(1)
              .invokestatic("java/util/Arrays", "fill", "([JJ)V"),
              "java/lang/NullPointerException", 1 << 2)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysFillExtraErrorsCaught", "()I", 6, 1, c)

    # 4. longParseLongTest()I -> returns 1
    c = CodeBuilder(cb)
    lcases = [
        ("0", 0),
        ("-0", 0),
        ("+0", 0),
        ("42", 42),
        ("+42", 42),
        ("-42", -42),
        ("0000000000000000000042", 42),
        ("-0000000000000000000042", -42),
        ("9223372036854775807", INT64_MAX),
        ("+9223372036854775807", INT64_MAX),
        ("-9223372036854775808", INT64_MIN),
    ]
    for i, (text, expected) in enumerate(lcases):
        c.ldc_str(text).invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;)J")
        c.ldc_long(expected).op(OP_LCMP).branch(OP_IFEQ, f"pl_{i}")
        fail_ret(c, 10 + i)
        c.label(f"pl_{i}")
    # Round-trip with String.valueOf(INT64_MIN) and String.valueOf(INT64_MAX)
    c.ldc_long(INT64_MIN).invokestatic("java/lang/String", "valueOf", "(J)Ljava/lang/String;")
    c.invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;)J")
    c.ldc_long(INT64_MIN).op(OP_LCMP).branch(OP_IFEQ, "pl_rt0")
    fail_ret(c, 30)
    c.label("pl_rt0")
    c.ldc_long(INT64_MAX).invokestatic("java/lang/String", "valueOf", "(J)Ljava/lang/String;")
    c.invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;)J")
    c.ldc_long(INT64_MAX).op(OP_LCMP).branch(OP_IFEQ, "ok")
    fail_ret(c, 31)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longParseLongTest", "()I", 6, 0, c)

    # 5. longParseLongErrorsCaught()I -> bitmask 65535
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    bad_longs = [
        ("null", lambda: c.op(OP_ACONST_NULL), "java/lang/NumberFormatException", 1 << 0),
        ("empty", lambda: c.ldc_str(""), "java/lang/NumberFormatException", 1 << 1),
        ("plus", lambda: c.ldc_str("+"), "java/lang/NumberFormatException", 1 << 2),
        ("minus", lambda: c.ldc_str("-"), "java/lang/NumberFormatException", 1 << 3),
        ("maxp1", lambda: c.ldc_str("9223372036854775808"), "java/lang/NumberFormatException", 1 << 4),
        ("minm1", lambda: c.ldc_str("-9223372036854775809"), "java/lang/NumberFormatException", 1 << 5),
        ("lws", lambda: c.ldc_str(" 1"), "java/lang/NumberFormatException", 1 << 6),
        ("tws", lambda: c.ldc_str("1 "), "java/lang/NumberFormatException", 1 << 7),
        ("alpha", lambda: c.ldc_str("12a"), "java/lang/NumberFormatException", 1 << 8),
        ("pp1", lambda: c.ldc_str("++1"), "java/lang/NumberFormatException", 1 << 9),
        ("mm1", lambda: c.ldc_str("--1"), "java/lang/NumberFormatException", 1 << 10),
        ("bigpos", lambda: c.ldc_str("9223372036854775810"), "java/lang/NumberFormatException", 1 << 11),
        ("bigneg", lambda: c.ldc_str("-9223372036854775810"), "java/lang/NumberFormatException", 1 << 12),
        ("nonascii", lambda: c.ldc_str("\u00e9"), "java/lang/NumberFormatException", 1 << 13),
        ("nul", lambda: emit_mutf8_chars(c, [0]), "java/lang/IllegalArgumentException", 1 << 14),
        ("uscore", lambda: c.ldc_str("1_0"), "java/lang/RuntimeException", 1 << 15),
    ]
    for name, push_arg, exc, bit in bad_longs:
        def _emit(pa=push_arg) -> None:
            pa()
            c.invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;)J").op(OP_POP2)
        catch_bit(c, name, _emit, exc, bit)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longParseLongErrorsCaught", "()I", 6, 1, c)

    # 6. stringReplaceTest()I -> returns 1
    c = CodeBuilder(cb)
    # Basic ASCII replace
    c.ldc_str("banana").ldc_int(ord('a')).ldc_int(ord('o'))
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.ldc_str("bonono").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "rp1")
    fail_ret(c, 10)
    c.label("rp1")
    # No match -> returns `this` identity
    c.ldc_str("banana").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_int(ord('z')).ldc_int(ord('q'))
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "rp2")
    fail_ret(c, 11)
    c.label("rp2")
    # oldChar == newChar -> returns `this` identity
    c.op(OP_ALOAD_0).ldc_int(ord('a')).ldc_int(ord('a'))
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "rp3")
    fail_ret(c, 12)
    c.label("rp3")
    # Empty string -> returns `this` identity
    c.ldc_str("").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_int(0).ldc_int(ord('x'))
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "rp4")
    fail_ret(c, 13)
    c.label("rp4")
    # MUTF-8 shrink: \u0000 (2B) -> 'x' (1B)
    emit_mutf8_chars(c, [0, ord('a'), 0])
    c.ldc_int(0).ldc_int(ord('x'))
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.ldc_str("xax").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "rp5")
    fail_ret(c, 14)
    c.label("rp5")
    # MUTF-8 expand: 'x' (1B) -> \u0000 (2B)
    c.ldc_str("xax").ldc_int(ord('x')).ldc_int(0)
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "length", "()I").iconst(3).branch(OP_IF_ICMPEQ, "rp6")
    fail_ret(c, 15)
    c.label("rp6")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").branch(OP_IFEQ, "rp7")
    fail_ret(c, 16)
    c.label("rp7")
    c.op(OP_ALOAD_0).iconst(1).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(ord('a')).branch(OP_IF_ICMPEQ, "rp8")
    fail_ret(c, 17)
    c.label("rp8")
    c.op(OP_ALOAD_0).iconst(2).invokevirtual("java/lang/String", "charAt", "(I)C").branch(OP_IFEQ, "rp9")
    fail_ret(c, 18)
    c.label("rp9")
    # MUTF-8 2B -> 3B (\u00e9 -> \u4e2d) and 3B -> 1B (\u4e2d -> '!')
    c.ldc_str("a\u00e9b").ldc_int(0x00E9).ldc_int(0x4E2D)
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.op(OP_DUP).ldc_str("a\u4e2db").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "rp10")
    fail_ret(c, 19)
    c.label("rp10")
    c.ldc_int(0x4E2D).ldc_int(ord('!'))
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.ldc_str("a!b").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "rp11")
    fail_ret(c, 20)
    c.label("rp11")
    # Preserves \u0000 while replacing BMP char
    emit_mutf8_chars(c, [0, 0x4E2D, 0])
    c.ldc_int(0x4E2D).ldc_int(0x00E9)
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.op(OP_ASTORE_0)
    emit_mutf8_chars(c, [0, 0x00E9, 0])
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "rp12")
    fail_ret(c, 21)
    c.label("rp12")
    # High bits in int argument truncated to 16-bit char
    c.ldc_str("ab").ldc_int(0x10000 | ord('a')).ldc_int(0x20000 | ord('Z'))
    c.invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.ldc_str("Zb").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "ok")
    fail_ret(c, 22)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringReplaceTest", "()I", 6, 1, c)

    # 7. stringCaseTest()I -> returns 1
    c = CodeBuilder(cb)
    c.ldc_str("Hello, World! 123").invokevirtual("java/lang/String", "toUpperCase", "()Ljava/lang/String;")
    c.ldc_str("HELLO, WORLD! 123").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "sc1")
    fail_ret(c, 10)
    c.label("sc1")
    c.ldc_str("Hello, World! 123").invokevirtual("java/lang/String", "toLowerCase", "()Ljava/lang/String;")
    c.ldc_str("hello, world! 123").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "sc2")
    fail_ret(c, 11)
    c.label("sc2")
    # Unchanged -> returns `this` identity
    c.ldc_str("ABC123!").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "toUpperCase", "()Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "sc3")
    fail_ret(c, 12)
    c.label("sc3")
    c.ldc_str("abc123!").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "toLowerCase", "()Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "sc4")
    fail_ret(c, 13)
    c.label("sc4")
    c.ldc_str("").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "toUpperCase", "()Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "sc5")
    fail_ret(c, 14)
    c.label("sc5")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "toLowerCase", "()Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "sc6")
    fail_ret(c, 15)
    c.label("sc6")
    # Non-ASCII MUTF-8 and \u0000 preserved verbatim
    emit_mutf8_chars(c, [ord('a'), 0x00E9, 0x4E2D, 0, ord('z')])
    c.invokevirtual("java/lang/String", "toUpperCase", "()Ljava/lang/String;")
    c.op(OP_ASTORE_0)
    emit_mutf8_chars(c, [ord('A'), 0x00E9, 0x4E2D, 0, ord('Z')])
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "sc7")
    fail_ret(c, 16)
    c.label("sc7")
    emit_mutf8_chars(c, [ord('A'), 0x00C9, 0x4E2D, 0, ord('Z')])
    c.invokevirtual("java/lang/String", "toLowerCase", "()Ljava/lang/String;")
    c.op(OP_ASTORE_0)
    emit_mutf8_chars(c, [ord('a'), 0x00C9, 0x4E2D, 0, ord('z')])
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "sc8")
    fail_ret(c, 17)
    c.label("sc8")
    # Only non-ASCII + \u0000 -> returns `this` identity for both
    emit_mutf8_chars(c, [0x00E9, 0x4E2D, 0])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "toUpperCase", "()Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "sc9")
    fail_ret(c, 18)
    c.label("sc9")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "toLowerCase", "()Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "ok")
    fail_ret(c, 19)
    c.label("ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringCaseTest", "()I", 6, 1, c)

    # 8. stringW8ErrorsCaught()I -> bitmask 7
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    catch_bit(c, "rep_npe", lambda: c.op(OP_ACONST_NULL).ldc_int(ord('a')).ldc_int(ord('b'))
              .invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;").op(OP_POP),
              "java/lang/NullPointerException", 1 << 0)
    catch_bit(c, "up_npe", lambda: c.op(OP_ACONST_NULL)
              .invokevirtual("java/lang/String", "toUpperCase", "()Ljava/lang/String;").op(OP_POP),
              "java/lang/NullPointerException", 1 << 1)
    catch_bit(c, "lo_npe", lambda: c.op(OP_ACONST_NULL)
              .invokevirtual("java/lang/String", "toLowerCase", "()Ljava/lang/String;").op(OP_POP),
              "java/lang/NullPointerException", 1 << 2)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringW8ErrorsCaught", "()I", 6, 1, c)

    # 9. wave8GcStress(I)I -> keeps receiver ONLY on stack across replace/toUpperCase/toLowerCase/parseLong
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)   # sum = 0
    c.iconst(1).op(OP_ISTORE_2)   # i = 1
    c.label("loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "done")
    # Build "\u0000" + i + "\u0000a\u00e9", replace \u0000 -> 'x' (shrink), 'x' -> \u0000 (expand),
    # toUpperCase(), toLowerCase(), verify charAt(0) == 0 and length > 2
    c.new("java/lang/StringBuilder").op(OP_DUP)
    c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.op(OP_ILOAD_2).invokevirtual("java/lang/StringBuilder", "append", "(I)Ljava/lang/StringBuilder;")
    c.iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.ldc_str("a\u00e9").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.iconst(0).ldc_int(ord('x')).invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.ldc_int(ord('x')).iconst(0).invokevirtual("java/lang/String", "replace", "(CC)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "toUpperCase", "()Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "toLowerCase", "()Ljava/lang/String;")
    c.op(OP_DUP).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").branch(OP_IFEQ, "gc_ok1")
    fail_ret(c, -1)
    c.label("gc_ok1")
    c.op(OP_DUP).invokevirtual("java/lang/String", "length", "()I")
    c.iconst(3).op(OP_ISUB)
    c.iconst(1).op(OP_SWAP)
    c.invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;)J")
    c.op(OP_L2I).op(OP_ILOAD_1).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave8GcStress", "(I)I", 8, 3, c)

    return cb.build()


def build_wave8_malformed_ops() -> bytes:
    """Malformed operand type checks for Wave 8 built-in helpers."""
    cb = ClassBuilder("Wave8BadOps")

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_SHORT).iconst(2).u1(OP_NEWARRAY, T_SHORT)
    c.invokestatic("java/util/Arrays", "equals", "([C[C)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "equalsCharOnShortArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(2).u1(OP_NEWARRAY, T_CHAR)
    c.invokestatic("java/util/Arrays", "equals", "([S[S)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "equalsShortOnCharArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).iconst(2).u1(OP_NEWARRAY, T_INT)
    c.invokestatic("java/util/Arrays", "equals", "([J[J)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "equalsLongOnIntArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).iconst(2).u1(OP_NEWARRAY, T_SHORT)
    c.invokestatic("java/util/Arrays", "equals", "([C[C)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "equalsCharOnOneNullOneShort", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_SHORT).ldc_int(ord('A'))
    c.invokestatic("java/util/Arrays", "fill", "([CC)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "fillCharOnShortArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(1)
    c.invokestatic("java/util/Arrays", "fill", "([SS)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "fillShortOnCharArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).ldc_long(1)
    c.invokestatic("java/util/Arrays", "fill", "([JJ)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "fillLongOnIntArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).new("java/lang/StringBuilder").op(OP_DUP)
    c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/util/Arrays", "fill", "([JJ)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "fillLongWithObject", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "parseLongWithObject", "()V", 4, 0, c)

    return cb.build()


def build_wave10_test() -> bytes:
    """Wave 10: Arrays.equals/fill([Z), StringBuilder.delete/setLength, multianewarray [[C/[[S/[[J."""
    cb = ClassBuilder("Wave10Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def catch_bit(c: CodeBuilder, name: str, emit_body, exc_cls: str, bit: int) -> None:
        s_lbl = f"{name}_s"
        e_lbl = f"{name}_e"
        h_lbl = f"{name}_h"
        d_lbl = f"{name}_d"
        c.label(s_lbl)
        emit_body()
        c.label(e_lbl)
        c.branch(OP_GOTO, d_lbl)
        c.label(h_lbl)
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(d_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, exc_cls)

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    # 1. arraysBoolTest()I -> returns 1
    c = CodeBuilder(cb)
    # null / empty / identity
    c.op(OP_ACONST_NULL).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFNE, "z1")
    fail_ret(c, 10)
    c.label("z1")
    c.op(OP_ACONST_NULL).iconst(0).u1(OP_NEWARRAY, T_BOOLEAN).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFEQ, "z2")
    fail_ret(c, 11)
    c.label("z2")
    c.iconst(0).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFEQ, "z3")
    fail_ret(c, 12)
    c.label("z3")
    c.iconst(0).u1(OP_NEWARRAY, T_BOOLEAN).iconst(0).u1(OP_NEWARRAY, T_BOOLEAN)
    c.invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFNE, "z4")
    fail_ret(c, 13)
    c.label("z4")
    c.iconst(0).u1(OP_NEWARRAY, T_BOOLEAN).iconst(1).invokestatic("java/util/Arrays", "fill", "([ZZ)V")
    # Allocate a (local 0) and b (local 1) of length 4
    c.iconst(4).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_ASTORE_0)
    c.iconst(4).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFNE, "z5")
    fail_ret(c, 14)
    c.label("z5")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFNE, "z6")
    fail_ret(c, 15)
    c.label("z6")
    # fill(a, true) -> all 1s
    c.op(OP_ALOAD_0).iconst(1).invokestatic("java/util/Arrays", "fill", "([ZZ)V")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFEQ, "z7")
    fail_ret(c, 16)
    c.label("z7")
    c.op(OP_ALOAD_0).iconst(3).op(OP_BALOAD).iconst(1).branch(OP_IF_ICMPEQ, "z8")
    fail_ret(c, 17)
    c.label("z8")
    # fill(b, 3) -> masked to bit 0 (1), equals(a, b) == true
    c.op(OP_ALOAD_1).iconst(3).invokestatic("java/util/Arrays", "fill", "([ZZ)V")
    c.op(OP_ALOAD_1).iconst(0).op(OP_BALOAD).iconst(1).branch(OP_IF_ICMPEQ, "z9")
    fail_ret(c, 18)
    c.label("z9")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFNE, "z10")
    fail_ret(c, 19)
    c.label("z10")
    # fill(a, 2) -> masked to 0 (false), b[0]=0 -> check difference
    c.op(OP_ALOAD_0).iconst(2).invokestatic("java/util/Arrays", "fill", "([ZZ)V")
    c.op(OP_ALOAD_0).iconst(2).op(OP_BALOAD).branch(OP_IFEQ, "z11")
    fail_ret(c, 20)
    c.label("z11")
    c.op(OP_ALOAD_1).iconst(0).invokestatic("java/util/Arrays", "fill", "([ZZ)V")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFNE, "z12")
    fail_ret(c, 21)
    c.label("z12")
    # bit-0 equality for raw bastore(2) vs bastore(0) and bastore(3) vs bastore(1)
    c.op(OP_ALOAD_0).iconst(1).iconst(2).op(OP_BASTORE)
    c.op(OP_ALOAD_1).iconst(1).iconst(0).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(3).iconst(3).op(OP_BASTORE)
    c.op(OP_ALOAD_1).iconst(3).iconst(1).op(OP_BASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFNE, "z13")
    fail_ret(c, 22)
    c.label("z13")
    # different element at last index -> false
    c.op(OP_ALOAD_1).iconst(3).iconst(0).op(OP_BASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFEQ, "z14")
    fail_ret(c, 23)
    c.label("z14")
    # different length -> false
    c.op(OP_ALOAD_0).iconst(3).u1(OP_NEWARRAY, T_BOOLEAN).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFEQ, "z_ok")
    fail_ret(c, 24)
    c.label("z_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysBoolTest", "()I", 6, 2, c)

    # 2. arraysBoolErrorsCaught()I -> returns 1
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    catch_bit(c, "z_fill_null",
              lambda: c.op(OP_ACONST_NULL).iconst(1).invokestatic("java/util/Arrays", "fill", "([ZZ)V"),
              "java/lang/NullPointerException", 1 << 0)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysBoolErrorsCaught", "()I", 4, 1, c)

    # 3. stringBuilderDeleteTest()I -> returns 1
    c = CodeBuilder(cb)
    # empty delete(0, 0) and delete(0, 5)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(0).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "sd1")
    fail_ret(c, 10)
    c.label("sd1")
    c.op(OP_ALOAD_0).iconst(0).iconst(5).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "sd2")
    fail_ret(c, 11)
    c.label("sd2")
    # "abcdef".delete(1, 4) -> "aef"
    c.op(OP_ALOAD_0).ldc_str("abcdef").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(1).iconst(4).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;")
    c.op(OP_DUP).op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "sd3")
    fail_ret(c, 12)
    c.label("sd3")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("aef").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "sd4")
    fail_ret(c, 13)
    c.label("sd4")
    # no-op delete(2, 2) -> "aef"
    c.op(OP_ALOAD_0).iconst(2).iconst(2).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("aef").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "sd5")
    fail_ret(c, 14)
    c.label("sd5")
    # clamped end delete(2, 99) -> "ae"
    c.op(OP_ALOAD_0).iconst(2).s1(OP_BIPUSH, 99).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("ae").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "sd6")
    fail_ret(c, 15)
    c.label("sd6")
    # delete(0, 2) -> ""
    c.op(OP_ALOAD_0).iconst(0).iconst(2).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFEQ, "sd7")
    fail_ret(c, 16)
    c.label("sd7")
    # MUTF-8 boundary test: ['a', '\u0000', '\u00E9', '\u20AC', 'z'] (len 5)
    emit_sb_chars(c, [ord('a'), 0, 0x00E9, 0x20AC, ord('z')])
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(1).iconst(3).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).invokevirtual("java/lang/String", "length", "()I").iconst(3).branch(OP_IF_ICMPEQ, "sd8")
    fail_ret(c, 17)
    c.label("sd8")
    c.op(OP_ALOAD_2).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(ord('a')).branch(OP_IF_ICMPEQ, "sd9")
    fail_ret(c, 18)
    c.label("sd9")
    c.op(OP_ALOAD_2).iconst(1).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(0x20AC).branch(OP_IF_ICMPEQ, "sd10")
    fail_ret(c, 19)
    c.label("sd10")
    c.op(OP_ALOAD_2).iconst(2).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(ord('z')).branch(OP_IF_ICMPEQ, "sd11")
    fail_ret(c, 20)
    c.label("sd11")
    # Delete 3-byte char '\u20AC' -> "az"
    c.op(OP_ALOAD_1).iconst(1).iconst(2).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("az").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "sd_ok")
    fail_ret(c, 21)
    c.label("sd_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringBuilderDeleteTest", "()I", 6, 3, c)

    # 4. stringBuilderSetLengthTest()I -> returns 1
    c = CodeBuilder(cb)
    # empty setLength(0)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFEQ, "sl1")
    fail_ret(c, 10)
    c.label("sl1")
    # extend empty to 3 -> "\u0000\u0000\u0000"
    c.op(OP_ALOAD_0).iconst(3).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").iconst(3).branch(OP_IF_ICMPEQ, "sl2")
    fail_ret(c, 11)
    c.label("sl2")
    c.op(OP_ALOAD_0).ldc_int(ord('x')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/String", "length", "()I").iconst(4).branch(OP_IF_ICMPEQ, "sl3")
    fail_ret(c, 12)
    c.label("sl3")
    c.op(OP_ALOAD_1).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").branch(OP_IFEQ, "sl4")
    fail_ret(c, 13)
    c.label("sl4")
    c.op(OP_ALOAD_1).iconst(2).invokevirtual("java/lang/String", "charAt", "(I)C").branch(OP_IFEQ, "sl5")
    fail_ret(c, 14)
    c.label("sl5")
    c.op(OP_ALOAD_1).iconst(3).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(ord('x')).branch(OP_IF_ICMPEQ, "sl6")
    fail_ret(c, 15)
    c.label("sl6")
    # same length is no-op
    c.op(OP_ALOAD_0).iconst(4).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").iconst(4).branch(OP_IF_ICMPEQ, "sl7")
    fail_ret(c, 16)
    c.label("sl7")
    # shrink to 2
    c.op(OP_ALOAD_0).iconst(2).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").iconst(2).branch(OP_IF_ICMPEQ, "sl8")
    fail_ret(c, 17)
    c.label("sl8")
    # MUTF-8 shrink & extend: "a\u00E9\u20ACb" (len 4)
    emit_sb_chars(c, [ord('a'), 0x00E9, 0x20AC, ord('b')])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(3).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(2).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(0x20AC).branch(OP_IF_ICMPEQ, "sl9")
    fail_ret(c, 18)
    c.label("sl9")
    c.op(OP_ALOAD_0).iconst(5).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/String", "length", "()I").iconst(5).branch(OP_IF_ICMPEQ, "sl10")
    fail_ret(c, 19)
    c.label("sl10")
    c.op(OP_ALOAD_1).iconst(4).invokevirtual("java/lang/String", "charAt", "(I)C").branch(OP_IFEQ, "sl11")
    fail_ret(c, 20)
    c.label("sl11")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFEQ, "sl12")
    fail_ret(c, 21)
    c.label("sl12")
    # Exact cap boundary: 2048 * 2 == 4096 == JVM_MAX_STRINGBUILDER_CAP succeeds
    c.op(OP_ALOAD_0).s2(OP_SIPUSH, 2048).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").s2(OP_SIPUSH, 2048).branch(OP_IF_ICMPEQ, "sl13")
    fail_ret(c, 22)
    c.label("sl13")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.s2(OP_SIPUSH, 2047).invokevirtual("java/lang/String", "charAt", "(I)C").branch(OP_IFEQ, "sl_ok")
    fail_ret(c, 23)
    c.label("sl_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringBuilderSetLengthTest", "()I", 6, 2, c)

    # 5. stringBuilderW10ErrorsCaught()I -> bitmask 127
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abc").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_1)
    catch_bit(c, "d_neg",
              lambda: c.op(OP_ALOAD_1).iconst(-1).iconst(0).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 0)
    catch_bit(c, "d_gt_len",
              lambda: c.op(OP_ALOAD_1).iconst(4).iconst(5).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 1)
    catch_bit(c, "d_gt_end",
              lambda: c.op(OP_ALOAD_1).iconst(2).iconst(1).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 2)
    catch_bit(c, "d_both_neg",
              lambda: c.op(OP_ALOAD_1).iconst(-1).iconst(-1).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 3)
    catch_bit(c, "sl_neg",
              lambda: c.op(OP_ALOAD_1).iconst(-1).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V"),
              "java/lang/StringIndexOutOfBoundsException", 1 << 4)
    # empty setLength(2049) -> 4098 > 4096 bytes -> OutOfMemoryError
    catch_bit(c, "sl_oom_empty",
              lambda: c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
                       .s2(OP_SIPUSH, 2049).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V"),
              "java/lang/OutOfMemoryError", 1 << 5)
    # "a" setLength(2048) (4095 B OK), then setLength(2049) (4097 B > 4096) -> OutOfMemoryError
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("a").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).s2(OP_SIPUSH, 2048).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    catch_bit(c, "sl_oom_odd",
              lambda: c.op(OP_ALOAD_2).s2(OP_SIPUSH, 2049).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V"),
              "java/lang/OutOfMemoryError", 1 << 6)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringBuilderW10ErrorsCaught", "()I", 6, 3, c)

    # 6. multiNewArrayExtraPrimTest()I -> returns 1
    c = CodeBuilder(cb)
    # [[C (2x3)
    c.iconst(2).iconst(3).multianewarray("[[C", 2).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("[[C").branch(OP_IFNE, "mc1")
    fail_ret(c, 10)
    c.label("mc1")
    c.op(OP_ALOAD_0).instanceof("[[S").branch(OP_IFEQ, "mc2")
    fail_ret(c, 11)
    c.label("mc2")
    c.op(OP_ALOAD_0).instanceof("[Ljava/lang/Object;").branch(OP_IFNE, "mc3")
    fail_ret(c, 12)
    c.label("mc3")
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).instanceof("[C").branch(OP_IFNE, "mc4")
    fail_ret(c, 13)
    c.label("mc4")
    c.op(OP_ALOAD_0).iconst(0).op(OP_AALOAD).iconst(2).ldc_int(0x20AC).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(1).op(OP_CALOAD).branch(OP_IFEQ, "mc5")
    fail_ret(c, 14)
    c.label("mc5")
    c.op(OP_ALOAD_0).iconst(0).op(OP_AALOAD).iconst(2).op(OP_CALOAD).ldc_int(0x20AC).branch(OP_IF_ICMPEQ, "mc6")
    fail_ret(c, 15)
    c.label("mc6")
    # [[S (2x3) with sign extension check
    c.iconst(2).iconst(3).multianewarray("[[S", 2).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("[[S").branch(OP_IFNE, "ms1")
    fail_ret(c, 20)
    c.label("ms1")
    c.op(OP_ALOAD_0).instanceof("[[C").branch(OP_IFEQ, "ms2")
    fail_ret(c, 21)
    c.label("ms2")
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(0).s2(OP_SIPUSH, -12345).op(OP_SASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(0).op(OP_SALOAD).s2(OP_SIPUSH, -12345).branch(OP_IF_ICMPEQ, "ms3")
    fail_ret(c, 22)
    c.label("ms3")
    c.op(OP_ALOAD_0).iconst(0).op(OP_AALOAD).iconst(2).op(OP_SALOAD).branch(OP_IFEQ, "ms4")
    fail_ret(c, 23)
    c.label("ms4")
    # [[J (2x3)
    c.iconst(2).iconst(3).multianewarray("[[J", 2).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("[[J").branch(OP_IFNE, "mj1")
    fail_ret(c, 30)
    c.label("mj1")
    c.op(OP_ALOAD_0).instanceof("[[I").branch(OP_IFEQ, "mj2")
    fail_ret(c, 31)
    c.label("mj2")
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(2).ldc_long(0x123456789ABCDEF0).op(OP_LASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(2).op(OP_LALOAD).ldc_long(0x123456789ABCDEF0).op(OP_LCMP).branch(OP_IFEQ, "mj3")
    fail_ret(c, 32)
    c.label("mj3")
    c.op(OP_ALOAD_0).iconst(0).op(OP_AALOAD).iconst(0).op(OP_LALOAD).ldc_long(0).op(OP_LCMP).branch(OP_IFEQ, "mj4")
    fail_ret(c, 33)
    c.label("mj4")
    # [[[J (2x2x2)
    c.iconst(2).iconst(2).iconst(2).multianewarray("[[[J", 3).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(0).op(OP_AALOAD).iconst(1).ldc_long(-999999999999).op(OP_LASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).iconst(0).op(OP_AALOAD).iconst(1).op(OP_LALOAD).ldc_long(-999999999999).op(OP_LCMP).branch(OP_IFEQ, "mj5")
    fail_ret(c, 34)
    c.label("mj5")
    # partial [[C dims=1 -> outer len 3, slot 0 is null
    c.iconst(3).multianewarray("[[C", 1).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).op(OP_ARRAYLENGTH).iconst(3).branch(OP_IF_ICMPEQ, "mp1")
    fail_ret(c, 40)
    c.label("mp1")
    c.op(OP_ALOAD_0).iconst(0).op(OP_AALOAD).branch(OP_IFNULL, "mp2")
    fail_ret(c, 41)
    c.label("mp2")
    # 1D multianewarray [C, [S, [J
    c.iconst(2).multianewarray("[C", 1).instanceof("[C").branch(OP_IFNE, "m1c")
    fail_ret(c, 42)
    c.label("m1c")
    c.iconst(2).multianewarray("[S", 1).instanceof("[S").branch(OP_IFNE, "m1s")
    fail_ret(c, 43)
    c.label("m1s")
    c.iconst(2).multianewarray("[J", 1).instanceof("[J").branch(OP_IFNE, "m1j")
    fail_ret(c, 44)
    c.label("m1j")
    # zero-length dimensions
    c.iconst(0).iconst(3).multianewarray("[[C", 2).op(OP_ARRAYLENGTH).branch(OP_IFEQ, "mz1")
    fail_ret(c, 45)
    c.label("mz1")
    c.iconst(2).iconst(0).multianewarray("[[J", 2).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).op(OP_AALOAD).op(OP_ARRAYLENGTH).branch(OP_IFEQ, "mz2")
    fail_ret(c, 46)
    c.label("mz2")
    # negative inner dimension with outer 0 must still throw NegativeArraySizeException
    c.iconst(0).op(OP_ISTORE_0)
    catch_bit(c, "mn_neg",
              lambda: c.iconst(0).iconst(-1).multianewarray("[[S", 2).op(OP_POP),
              "java/lang/NegativeArraySizeException", 1)
    c.op(OP_ILOAD_0).iconst(1).branch(OP_IF_ICMPEQ, "m_ok")
    fail_ret(c, 47)
    c.label("m_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayExtraPrimTest", "()I", 6, 1, c)

    # 7. wave10GcStress(I)I -> returns iters * (iters + 1) / 2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)   # sum = 0
    c.iconst(1).op(OP_ISTORE_2)   # i = 1
    c.label("loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "done")
    # StringBuilder setLength (grow over initial 64B cap) + delete + toString
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_DUP).s1(OP_BIPUSH, 40).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.iconst(0).s1(OP_BIPUSH, 35).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "length", "()I").iconst(5).branch(OP_IF_ICMPEQ, "gs1")
    fail_ret(c, -1)
    c.label("gs1")
    # boolean[] fill/equals
    c.iconst(8).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_DUP).iconst(1).invokestatic("java/util/Arrays", "fill", "([ZZ)V")
    c.op(OP_DUP).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFNE, "gs2")
    fail_ret(c, -2)
    c.label("gs2")
    # multianewarray [[C / [[S / [[J
    c.iconst(2).iconst(4).multianewarray("[[C", 2).op(OP_POP)
    c.iconst(2).iconst(4).multianewarray("[[S", 2).op(OP_POP)
    c.iconst(2).iconst(3).multianewarray("[[J", 2).op(OP_POP)
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave10GcStress", "(I)I", 8, 3, c)

    return cb.build()


def build_wave10_malformed_ops() -> bytes:
    """Malformed operand and unsupported primitive checks for Wave 10."""
    cb = ClassBuilder("Wave10BadOps")

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(2).u1(OP_NEWARRAY, T_BYTE)
    c.invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "equalsBoolOnByteArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).iconst(2).u1(OP_NEWARRAY, T_BYTE)
    c.invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "equalsBoolOnOneNullOneByte", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(1)
    c.invokestatic("java/util/Arrays", "fill", "([ZZ)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "fillBoolOnByteArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).new("java/lang/StringBuilder").op(OP_DUP)
    c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/util/Arrays", "fill", "([ZZ)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "fillBoolWithObject", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(1).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbDeleteWithObject", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/StringBuilder", "setLength", "(I)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbSetLengthWithObject", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(1).multianewarray("[[D", 2).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayDouble", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(1).multianewarray("[[F", 2).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "multiNewArrayFloat", "()V", 4, 0, c)

    return cb.build()


def build_wave11_test() -> bytes:
    """Wave 11: Arrays.copyOf([Z), OP_BASTORE & 1 masking, String.substring(I), StringBuilder.reverse/insert."""
    cb = ClassBuilder("Wave11Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def catch_bit(c: CodeBuilder, name: str, emit_body, exc_cls: str, bit: int) -> None:
        s_lbl = f"{name}_s"
        e_lbl = f"{name}_e"
        h_lbl = f"{name}_h"
        d_lbl = f"{name}_d"
        c.label(s_lbl)
        emit_body()
        c.label(e_lbl)
        c.branch(OP_GOTO, d_lbl)
        c.label(h_lbl)
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(d_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, exc_cls)

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    def check_str_chars(c: CodeBuilder, local_idx: int, want: list[int], tag: str, base_err: int) -> None:
        c.op(OP_ALOAD_0 if local_idx == 0 else (OP_ALOAD_1 if local_idx == 1 else OP_ALOAD_2))
        c.invokevirtual("java/lang/String", "length", "()I")
        c.iconst(len(want)).branch(OP_IF_ICMPEQ, f"{tag}_len_ok")
        fail_ret(c, base_err)
        c.label(f"{tag}_len_ok")
        for i, ch in enumerate(want):
            c.op(OP_ALOAD_0 if local_idx == 0 else (OP_ALOAD_1 if local_idx == 1 else OP_ALOAD_2))
            c.iconst(i).invokevirtual("java/lang/String", "charAt", "(I)C")
            c.ldc_int(ch).branch(OP_IF_ICMPEQ, f"{tag}_c{i}")
            fail_ret(c, base_err + 1 + i)
            c.label(f"{tag}_c{i}")

    # 1. arraysCopyOfBoolTest()I -> returns 1
    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(1).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(1).iconst(0).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(2).iconst(1).op(OP_BASTORE)
    # copyOf(src, 0)
    c.op(OP_ALOAD_0).iconst(0).invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[Z").branch(OP_IFNE, "cz1")
    fail_ret(c, 10)
    c.label("cz1")
    c.op(OP_ALOAD_1).instanceof("[B").branch(OP_IFEQ, "cz2")
    fail_ret(c, 11)
    c.label("cz2")
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).branch(OP_IFEQ, "cz3")
    fail_ret(c, 12)
    c.label("cz3")
    # copyOf(src, 2) truncate
    c.op(OP_ALOAD_0).iconst(2).invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "cz4")
    fail_ret(c, 13)
    c.label("cz4")
    c.op(OP_ALOAD_1).iconst(0).op(OP_BALOAD).iconst(1).branch(OP_IF_ICMPEQ, "cz5")
    fail_ret(c, 14)
    c.label("cz5")
    c.op(OP_ALOAD_1).iconst(1).op(OP_BALOAD).branch(OP_IFEQ, "cz6")
    fail_ret(c, 15)
    c.label("cz6")
    # copyOf(src, 6) extend zero/false-filled & independent from src
    c.op(OP_ALOAD_0).iconst(6).invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(6).branch(OP_IF_ICMPEQ, "cz7")
    fail_ret(c, 16)
    c.label("cz7")
    c.op(OP_ALOAD_1).op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "cz8")
    fail_ret(c, 17)
    c.label("cz8")
    for idx, want in [(0, 1), (1, 0), (2, 1), (3, 0), (4, 0), (5, 0)]:
        c.op(OP_ALOAD_1).iconst(idx).op(OP_BALOAD).iconst(want).branch(OP_IF_ICMPEQ, f"cze{idx}")
        fail_ret(c, 20 + idx)
        c.label(f"cze{idx}")
    # mutate copy must not affect src
    c.op(OP_ALOAD_1).iconst(0).iconst(0).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(0).op(OP_BALOAD).iconst(1).branch(OP_IF_ICMPEQ, "cz9")
    fail_ret(c, 26)
    c.label("cz9")
    # copyOf(empty, 3) -> [0, 0, 0]
    c.iconst(0).u1(OP_NEWARRAY, T_BOOLEAN).iconst(3).invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(3).branch(OP_IF_ICMPEQ, "cz10")
    fail_ret(c, 27)
    c.label("cz10")
    for idx in range(3):
        c.op(OP_ALOAD_1).iconst(idx).op(OP_BALOAD).branch(OP_IFEQ, f"czz{idx}")
        fail_ret(c, 30 + idx)
        c.label(f"czz{idx}")
    # bit-0 masking through copyOf with non-0/1 ints
    vals = [2, 3, -1, -2, 0x101, 0x100]
    c.iconst(len(vals)).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_ASTORE_0)
    for i, v in enumerate(vals):
        c.op(OP_ALOAD_0).iconst(i).iconst(v).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(len(vals)).invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_ASTORE_1)
    for i, v in enumerate(vals):
        c.op(OP_ALOAD_1).iconst(i).op(OP_BALOAD).iconst(v & 1).branch(OP_IF_ICMPEQ, f"czm{i}")
        fail_ret(c, 40 + i)
        c.label(f"czm{i}")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z").branch(OP_IFNE, "cz_ok")
    fail_ret(c, 49)
    c.label("cz_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysCopyOfBoolTest", "()I", 6, 2, c)

    # 2. boolBastoreMaskTest()I -> returns 1
    c = CodeBuilder(cb)
    bvals = [0, 1, 2, 3, -1, -2, 127, -128, 256, 257]
    c.iconst(len(bvals)).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_ASTORE_0)
    for i, v in enumerate(bvals):
        c.op(OP_ALOAD_0).iconst(i).iconst(v).op(OP_BASTORE)
        c.op(OP_ALOAD_0).iconst(i).op(OP_BALOAD).iconst(v & 1).branch(OP_IF_ICMPEQ, f"bmz{i}")
        fail_ret(c, 10 + i)
        c.label(f"bmz{i}")
    # byte[] must preserve full signed 8-bit values
    svals = [(-1, -1), (-2, -2), (2, 2), (3, 3), (127, 127), (-128, -128), (255, -1), (256, 0)]
    c.iconst(len(svals)).u1(OP_NEWARRAY, T_BYTE).op(OP_ASTORE_1)
    for i, (inp, exp) in enumerate(svals):
        c.op(OP_ALOAD_1).iconst(i).iconst(inp).op(OP_BASTORE)
        c.op(OP_ALOAD_1).iconst(i).op(OP_BALOAD).iconst(exp).branch(OP_IF_ICMPEQ, f"bmb{i}")
        fail_ret(c, 30 + i)
        c.label(f"bmb{i}")
    # multianewarray [[Z masks, [[B preserves signed byte
    c.iconst(1).iconst(2).multianewarray("[[Z", 2).op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).iconst(0).op(OP_AALOAD).iconst(0).iconst(-3).op(OP_BASTORE)
    c.op(OP_ALOAD_2).iconst(0).op(OP_AALOAD).iconst(1).iconst(42).op(OP_BASTORE)
    c.op(OP_ALOAD_2).iconst(0).op(OP_AALOAD).iconst(0).op(OP_BALOAD).iconst(1).branch(OP_IF_ICMPEQ, "bmm0")
    fail_ret(c, 50)
    c.label("bmm0")
    c.op(OP_ALOAD_2).iconst(0).op(OP_AALOAD).iconst(1).op(OP_BALOAD).branch(OP_IFEQ, "bmm1")
    fail_ret(c, 51)
    c.label("bmm1")
    c.iconst(1).iconst(1).multianewarray("[[B", 2).op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).iconst(0).op(OP_AALOAD).iconst(0).iconst(-3).op(OP_BASTORE)
    c.op(OP_ALOAD_2).iconst(0).op(OP_AALOAD).iconst(0).op(OP_BALOAD).iconst(-3).branch(OP_IF_ICMPEQ, "bm_ok")
    fail_ret(c, 52)
    c.label("bm_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "boolBastoreMaskTest", "()I", 6, 3, c)

    # 3. stringSubstring1ArgTest()I -> returns 1
    c = CodeBuilder(cb)
    # "".substring(0) == ""
    c.ldc_str("").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "ss1")
    fail_ret(c, 10)
    c.label("ss1")
    # "hello".substring(0) == "hello"
    c.ldc_str("hello").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "ss2")
    fail_ret(c, 11)
    c.label("ss2")
    # "hello".substring(2).equals("llo")
    c.op(OP_ALOAD_0).iconst(2).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;")
    c.ldc_str("llo").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "ss3")
    fail_ret(c, 12)
    c.label("ss3")
    # "hello".substring(5).equals("")
    c.op(OP_ALOAD_0).iconst(5).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;")
    c.ldc_str("").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "ss4")
    fail_ret(c, 13)
    c.label("ss4")
    # MUTF-8: "a\u0000\u00E9\u20ACb"
    emit_sb_chars(c, [ord('a'), 0x0000, 0x00E9, 0x20AC, ord('b')])
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;").op(OP_ASTORE_1)
    check_str_chars(c, 1, [0x0000, 0x00E9, 0x20AC, ord('b')], "ss_m1", 20)
    c.op(OP_ALOAD_0).iconst(2).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;").op(OP_ASTORE_1)
    check_str_chars(c, 1, [0x00E9, 0x20AC, ord('b')], "ss_m2", 30)
    c.op(OP_ALOAD_0).iconst(3).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;").op(OP_ASTORE_1)
    check_str_chars(c, 1, [0x20AC, ord('b')], "ss_m3", 40)
    c.op(OP_ALOAD_0).iconst(4).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;")
    c.ldc_str("b").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "ss5")
    fail_ret(c, 50)
    c.label("ss5")
    c.op(OP_ALOAD_0).iconst(5).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "length", "()I").branch(OP_IFEQ, "ss_ok")
    fail_ret(c, 51)
    c.label("ss_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringSubstring1ArgTest", "()I", 6, 2, c)

    # 4. stringBuilderReverseTest()I -> returns 1
    c = CodeBuilder(cb)
    # empty reverse returns this
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "rv1")
    fail_ret(c, 10)
    c.label("rv1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFEQ, "rv2")
    fail_ret(c, 11)
    c.label("rv2")
    # single char
    c.op(OP_ALOAD_0).ldc_str("a").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;").invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("a").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "rv3")
    fail_ret(c, 12)
    c.label("rv3")
    # even ASCII "abcd" -> "dcba"
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abcd").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("dcba").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "rv4")
    fail_ret(c, 13)
    c.label("rv4")
    # odd ASCII "abcde" -> "edcba"
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abcde").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("edcba").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "rv5")
    fail_ret(c, 14)
    c.label("rv5")
    # MUTF-8 mixed 1/2/3-byte + NUL + double reverse
    mixed = [ord('a'), 0x0000, 0x00E9, 0x20AC, ord('z')]
    emit_sb_chars(c, mixed)
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    check_str_chars(c, 1, list(reversed(mixed)), "rv_mix", 20)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    check_str_chars(c, 1, mixed, "rv_mix2", 30)
    # Surrogate-pair cases (exact OpenJDK StringBuilder.reverse semantics)
    surrogate_cases = [
        ("sur1", [ord('a'), 0xD83D, 0xDE00, ord('b')], [ord('b'), 0xD83D, 0xDE00, ord('a')], 40),
        ("sur2", [0xD83D, 0xDE00, 0xD83E], [0xD83E, 0xD83D, 0xDE00], 50),
        ("sur3", [0xD83D, 0xDE00, 0xDE01], [0xDE01, 0xD83D, 0xDE00], 60),
        ("sur4", [0xD83D, 0xD83E, 0xDE01], [0xD83E, 0xDE01, 0xD83D], 70),
        ("sur5", [0xDE00, 0xD83D], [0xD83D, 0xDE00], 80),
        ("sur6", [0xD83D, 0xDE00, 0xD83E, 0xDE01], [0xD83E, 0xDE01, 0xD83D, 0xDE00], 90),
    ]
    for tag, inp, want, err_base in surrogate_cases:
        emit_sb_chars(c, inp)
        c.invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;")
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
        check_str_chars(c, 1, want, tag, err_base)
    # Double reverse on valid surrogate pair preserves original
    emit_sb_chars(c, [ord('a'), 0xD83D, 0xDE00, ord('b')])
    c.invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    check_str_chars(c, 1, [ord('a'), 0xD83D, 0xDE00, ord('b')], "sur_dbl", 100)
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringBuilderReverseTest", "()I", 6, 2, c)

    # 5. stringBuilderInsertTest()I -> returns 1
    c = CodeBuilder(cb)
    # Insert into empty at 0, returns this
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_str("ac").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "in1")
    fail_ret(c, 10)
    c.label("in1")
    # Insert middle, start, end, and empty no-ops
    c.op(OP_ALOAD_0).iconst(1).ldc_str("b").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(0).ldc_str("X").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(4).ldc_str("Y").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(2).ldc_str("").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("XabcY").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "in2")
    fail_ret(c, 11)
    c.label("in2")
    # Insert null -> "null" at start/middle/end
    c.op(OP_ALOAD_0).iconst(2).op(OP_ACONST_NULL).invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("XanullbcY").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "in3")
    fail_ret(c, 12)
    c.label("in3")
    # MUTF-8 insert at code-unit offset 2
    emit_sb_chars(c, [ord('a'), 0x0000, 0x00E9, 0x20AC, ord('b')])
    c.op(OP_ASTORE_0)
    emit_sb_chars(c, [ord('X'), 0x20AC])
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_2)
    c.op(OP_ALOAD_0).iconst(2).op(OP_ALOAD_2).invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    check_str_chars(c, 1, [ord('a'), 0x0000, ord('X'), 0x20AC, 0x00E9, 0x20AC, ord('b')], "in_m", 20)
    # Growth past initial 64B cap via insert
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_str("0123456789012345678901234567890123456789").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(20).ldc_str("ABCDEFGHIJKLMNOPQRSTUVWXYZ012345").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "length", "()I").s1(OP_BIPUSH, 72).branch(OP_IF_ICMPEQ, "in4")
    fail_ret(c, 30)
    c.label("in4")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.s1(OP_BIPUSH, 20).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(ord('A')).branch(OP_IF_ICMPEQ, "in5")
    fail_ret(c, 31)
    c.label("in5")
    # Exact cap boundary: setLength(2046) (4092 B) + insert(0, null) (+4 B = 4096 B) succeeds; insert(0, "") also succeeds
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).s2(OP_SIPUSH, 2046).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).iconst(0).op(OP_ACONST_NULL).invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).iconst(0).ldc_str("").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").s2(OP_SIPUSH, 2050).branch(OP_IF_ICMPEQ, "in6")
    fail_ret(c, 32)
    c.label("in6")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.iconst(0).iconst(4).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("null").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "in_ok")
    fail_ret(c, 33)
    c.label("in_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringBuilderInsertTest", "()I", 6, 3, c)

    # 6. wave11ErrorsCaught()I -> bitmask 1023 (10 bits)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    catch_bit(c, "cpz_npe",
              lambda: c.op(OP_ACONST_NULL).iconst(2).invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_POP),
              "java/lang/NullPointerException", 1 << 0)
    catch_bit(c, "cpz_neg",
              lambda: c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).iconst(-1).invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_POP),
              "java/lang/NegativeArraySizeException", 1 << 1)
    catch_bit(c, "ss_neg",
              lambda: c.ldc_str("abc").iconst(-1).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 2)
    catch_bit(c, "ss_gt",
              lambda: c.ldc_str("abc").iconst(4).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 3)
    catch_bit(c, "ss_empty_gt",
              lambda: c.ldc_str("").iconst(1).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 4)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abc").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_ASTORE_1)
    catch_bit(c, "in_neg",
              lambda: c.op(OP_ALOAD_1).iconst(-1).ldc_str("x").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 5)
    catch_bit(c, "in_gt",
              lambda: c.op(OP_ALOAD_1).iconst(4).ldc_str("x").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 6)
    # bounds checked before OOM on insert
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).s2(OP_SIPUSH, 2048).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    catch_bit(c, "in_oob_before_oom",
              lambda: c.op(OP_ALOAD_1).iconst(4).op(OP_ALOAD_2).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
                       .invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 7)
    # cap=4096 + "x" -> OutOfMemoryError
    catch_bit(c, "in_oom_str",
              lambda: c.op(OP_ALOAD_2).iconst(0).ldc_str("x").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/OutOfMemoryError", 1 << 8)
    # 4095 + null (4B = 4099 > 4096) -> OutOfMemoryError
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("a").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).s2(OP_SIPUSH, 2048).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    catch_bit(c, "in_oom_null",
              lambda: c.op(OP_ALOAD_2).iconst(0).op(OP_ACONST_NULL).invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/OutOfMemoryError", 1 << 9)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave11ErrorsCaught", "()I", 6, 3, c)

    # 7. wave11GcStress(I)I -> returns iters * (iters + 1) / 2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)   # sum = 0
    c.iconst(1).op(OP_ISTORE_2)   # i = 1
    c.label("loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "done")
    # boolean[] bastore mask + copyOf extend
    c.iconst(4).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_DUP).iconst(1).iconst(3).op(OP_BASTORE)
    c.iconst(12).invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z")
    c.iconst(1).op(OP_BALOAD).iconst(1).branch(OP_IF_ICMPEQ, "gs1")
    fail_ret(c, -1)
    c.label("gs1")
    # StringBuilder insert (grow past 64B cap) + reverse + toString + substring(I)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("0123456789012345678901234567890123456789").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(10).ldc_str("ABCDEFGHIJKLMNOPQRSTUVWXYZ012345").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.s1(OP_BIPUSH, 60).invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "length", "()I").s1(OP_BIPUSH, 12).branch(OP_IF_ICMPEQ, "gs2")
    fail_ret(c, -2)
    c.label("gs2")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave11GcStress", "(I)I", 8, 3, c)

    return cb.build()


def build_wave11_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 11."""
    cb = ClassBuilder("Wave11BadOps")

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(3)
    c.invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfBoolOnByteArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).iconst(3)
    c.invokestatic("java/util/Arrays", "copyOf", "([BI)[B").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfByteOnBoolArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).ldc_str("x")
    c.invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfBoolWithObjectLen", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_str("x")
    c.invokevirtual("java/lang/String", "substring", "(I)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "substring1WithObject", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("bad").ldc_str("x")
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertWithObjectOffset", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertWithNonStringObj", "()V", 6, 0, c)

    return cb.build()


def build_wave12_test() -> bytes:
    """Wave 12: StringBuilder.insert(I/J/C), String.isEmpty/concat/lastIndexOf, Arrays.copyOfRange([I/[B)."""
    cb = ClassBuilder("Wave12Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    def check_str_chars(c: CodeBuilder, local_idx: int, chars: list[int], tag: str, err_base: int) -> None:
        c.u1(OP_ALOAD, local_idx).invokevirtual("java/lang/String", "length", "()I")
        c.ldc_int(len(chars)).branch(OP_IF_ICMPEQ, f"{tag}_len_ok")
        fail_ret(c, err_base)
        c.label(f"{tag}_len_ok")
        for i, ch in enumerate(chars):
            c.u1(OP_ALOAD, local_idx).ldc_int(i).invokevirtual("java/lang/String", "charAt", "(I)C")
            c.ldc_int(ch).branch(OP_IF_ICMPEQ, f"{tag}_c{i}")
            fail_ret(c, err_base + 1 + i)
            c.label(f"{tag}_c{i}")

    def catch_bit(c: CodeBuilder, label: str, body_fn, exc_cls: str, bit: int) -> None:
        c.label(f"{label}_s")
        body_fn()
        c.label(f"{label}_e")
        c.branch(OP_GOTO, f"{label}_done")
        c.label(f"{label}_h")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"{label}_done")
        c.catch(f"{label}_s", f"{label}_e", f"{label}_h", exc_cls)

    # 1. sbInsertIntTest()I -> returns 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(0).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "ii1")
    fail_ret(c, 10)
    c.label("ii1")
    c.op(OP_ALOAD_0).iconst(1).iconst(42).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;")
    c.iconst(0).s1(OP_BIPUSH, -99).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;")
    c.iconst(3).ldc_int(2147483647).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;")
    c.iconst(0).ldc_int(-2147483648).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("-2147483648-992147483647042").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "ii2")
    fail_ret(c, 11)
    c.label("ii2")
    # MUTF-8 insert at code-unit offset 2
    emit_sb_chars(c, [ord('a'), 0x0000, 0x00E9, 0x20AC, ord('b')])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(2).s1(OP_BIPUSH, -7).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    check_str_chars(c, 1, [ord('a'), 0x0000, ord('-'), ord('7'), 0x00E9, 0x20AC, ord('b')], "ii_m", 20)
    # Growth past initial 64B cap via repeated insert(II)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.iconst(0).op(OP_ISTORE_2)
    c.label("ii_gl")
    c.op(OP_ILOAD_2).s1(OP_BIPUSH, 8).branch(OP_IF_ICMPGE, "ii_gd")
    c.op(OP_ALOAD_0).iconst(0).ldc_int(-2147483648).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "ii_gl")
    c.label("ii_gd")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").s1(OP_BIPUSH, 88).branch(OP_IF_ICMPEQ, "ii3")
    fail_ret(c, 30)
    c.label("ii3")
    # Exact cap boundary: setLength(2042) (4084B) + INT32_MIN (11B) = 4095B
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).s2(OP_SIPUSH, 2042).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).iconst(0).ldc_int(-2147483648).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").s2(OP_SIPUSH, 2053).branch(OP_IF_ICMPEQ, "ii4")
    fail_ret(c, 31)
    c.label("ii4")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.iconst(0).s1(OP_BIPUSH, 11).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("-2147483648").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "ii_ok")
    fail_ret(c, 32)
    c.label("ii_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertIntTest", "()I", 6, 3, c)

    # 2. sbInsertLongTest()I -> returns 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_long(0).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "ij1")
    fail_ret(c, 10)
    c.label("ij1")
    c.op(OP_ALOAD_0).iconst(1).ldc_long(42).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;")
    c.iconst(0).ldc_long(-99).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;")
    c.iconst(3).ldc_long(9223372036854775807).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;")
    c.iconst(0).ldc_long(-9223372036854775808).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("-9223372036854775808-999223372036854775807042").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "ij2")
    fail_ret(c, 11)
    c.label("ij2")
    # MUTF-8 insert at code-unit offset 2
    emit_sb_chars(c, [ord('a'), 0x0000, 0x00E9, 0x20AC, ord('b')])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(2).ldc_long(1234567890123).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    want_ij = [ord('a'), 0x0000] + [ord(ch) for ch in "1234567890123"] + [0x00E9, 0x20AC, ord('b')]
    check_str_chars(c, 1, want_ij, "ij_m", 20)
    # Exact cap boundary: setLength(2038) (4076B) + INT64_MIN (20B) = 4096B
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).s2(OP_SIPUSH, 2038).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).iconst(0).ldc_long(-9223372036854775808).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").s2(OP_SIPUSH, 2058).branch(OP_IF_ICMPEQ, "ij3")
    fail_ret(c, 40)
    c.label("ij3")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.iconst(0).s1(OP_BIPUSH, 20).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("-9223372036854775808").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "ij_ok")
    fail_ret(c, 41)
    c.label("ij_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertLongTest", "()I", 6, 2, c)

    # 3. sbInsertCharTest()I -> returns 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_int(ord('X')).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "ic1")
    fail_ret(c, 10)
    c.label("ic1")
    # Insert NUL (2B MUTF-8), 2B (0x00E9, 0x07FF), 3B (0x0800, 0x20AC, 0xFFFF), and masked >16-bit int
    c.op(OP_ALOAD_0).iconst(0).ldc_int(0x0000).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;")
    c.iconst(2).ldc_int(0x00E9).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;")
    c.iconst(1).ldc_int(0x07FF).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;")
    c.iconst(2).ldc_int(0x0800).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;")
    c.iconst(0).ldc_int(0x20AC).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;")
    c.iconst(5).ldc_int(0xFFFF).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;")
    c.iconst(6).ldc_int(0x10000 | ord('Z')).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    check_str_chars(c, 1, [0x20AC, 0x0000, 0x07FF, 0x0800, ord('X'), 0xFFFF, ord('Z'), 0x00E9], "ic_m", 20)
    # Exact cap boundary: setLength(2046) (4092B) + 0x20AC (3B) + '!' (1B) = 4096B
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).s2(OP_SIPUSH, 2046).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).iconst(0).ldc_int(0x20AC).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).iconst(0).ldc_int(ord('!')).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").s2(OP_SIPUSH, 2048).branch(OP_IF_ICMPEQ, "ic2")
    fail_ret(c, 30)
    c.label("ic2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(ord('!')).branch(OP_IF_ICMPEQ, "ic3")
    fail_ret(c, 31)
    c.label("ic3")
    c.op(OP_ALOAD_1).iconst(1).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(0x20AC).branch(OP_IF_ICMPEQ, "ic_ok")
    fail_ret(c, 32)
    c.label("ic_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertCharTest", "()I", 6, 2, c)

    # 4. stringIsEmptyConcatTest()I -> returns 1
    c = CodeBuilder(cb)
    c.ldc_str("").invokevirtual("java/lang/String", "isEmpty", "()Z").iconst(1).branch(OP_IF_ICMPEQ, "se1")
    fail_ret(c, 10)
    c.label("se1")
    c.ldc_str("a").invokevirtual("java/lang/String", "isEmpty", "()Z").branch(OP_IFEQ, "se2")
    fail_ret(c, 11)
    c.label("se2")
    emit_sb_chars(c, [0x0000])
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "isEmpty", "()Z").branch(OP_IFEQ, "se3")
    fail_ret(c, 12)
    c.label("se3")
    emit_sb_chars(c, [0x20AC])
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "isEmpty", "()Z").branch(OP_IFEQ, "se4")
    fail_ret(c, 13)
    c.label("se4")
    # s.concat("") returns `this` (reference identity)
    c.ldc_str("abc").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_str("").invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "se5")
    fail_ret(c, 14)
    c.label("se5")
    c.ldc_str("").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_str("").invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "se6")
    fail_ret(c, 15)
    c.label("se6")
    # "".concat("abc")
    c.ldc_str("").ldc_str("abc").invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;")
    c.ldc_str("abc").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "se7")
    fail_ret(c, 16)
    c.label("se7")
    # "hello".concat(" world")
    c.ldc_str("hello").ldc_str(" world").invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;")
    c.ldc_str("hello world").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "se8")
    fail_ret(c, 17)
    c.label("se8")
    # MUTF-8 concat
    emit_sb_chars(c, [ord('a'), 0x0000, 0x00E9])
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_0)
    emit_sb_chars(c, [0x20AC, ord('z')])
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;").op(OP_ASTORE_2)
    check_str_chars(c, 2, [ord('a'), 0x0000, 0x00E9, 0x20AC, ord('z')], "sc_m", 20)
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringIsEmptyConcatTest", "()I", 6, 3, c)

    # 5. stringLastIndexOfTest()I -> returns 1
    c = CodeBuilder(cb)
    checks_ascii = [
        ("", ord('a'), -1, 10),
        ("ababa", ord('a'), 4, 11),
        ("ababa", ord('b'), 3, 12),
        ("ababa", ord('c'), -1, 13),
        ("abc", -1, -1, 14),
        ("abc", 0x10000 | ord('a'), -1, 15),
    ]
    for i, (s, ch, want, err) in enumerate(checks_ascii):
        c.ldc_str(s).ldc_int(ch).invokevirtual("java/lang/String", "lastIndexOf", "(I)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"li_a{i}")
        fail_ret(c, err)
        c.label(f"li_a{i}")
    # MUTF-8 + surrogate pair UTF-16 code-unit indices:
    # 0:'a', 1:0x0000, 2:0x00E9, 3:0x20AC, 4:0xD83D, 5:0xDE00, 6:0x0000, 7:0x00E9, 8:0x20AC, 9:'z'
    chars_li = [ord('a'), 0x0000, 0x00E9, 0x20AC, 0xD83D, 0xDE00, 0x0000, 0x00E9, 0x20AC, ord('z')]
    emit_sb_chars(c, chars_li)
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ASTORE_0)
    checks_u16 = [
        (ord('a'), 0, 20),
        (0x0000, 6, 21),
        (0x00E9, 7, 22),
        (0x20AC, 8, 23),
        (0xD83D, 4, 24),
        (0xDE00, 5, 25),
        (ord('z'), 9, 26),
        (0xFFFF, -1, 27),
    ]
    for i, (ch, want, err) in enumerate(checks_u16):
        c.op(OP_ALOAD_0).ldc_int(ch).invokevirtual("java/lang/String", "lastIndexOf", "(I)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"li_u{i}")
        fail_ret(c, err)
        c.label(f"li_u{i}")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfTest", "()I", 6, 1, c)

    # 6. arraysCopyOfRangeTest()I -> returns 1
    c = CodeBuilder(cb)
    # int[] src = {10, 20, 30, 40, 50}
    c.iconst(5).u1(OP_NEWARRAY, T_INT).op(OP_ASTORE_0)
    for i, v in enumerate([10, 20, 30, 40, 50]):
        c.op(OP_ALOAD_0).iconst(i).s1(OP_BIPUSH, v).op(OP_IASTORE)
    # copyOfRange(src, 1, 4) -> [20, 30, 40]
    c.op(OP_ALOAD_0).iconst(1).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[I").branch(OP_IFNE, "ri1")
    fail_ret(c, 10)
    c.label("ri1")
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(3).branch(OP_IF_ICMPEQ, "ri2")
    fail_ret(c, 11)
    c.label("ri2")
    for i, want in enumerate([20, 30, 40]):
        c.op(OP_ALOAD_1).iconst(i).op(OP_IALOAD).s1(OP_BIPUSH, want).branch(OP_IF_ICMPEQ, f"ri_e{i}")
        fail_ret(c, 12 + i)
        c.label(f"ri_e{i}")
    # independence
    c.op(OP_ALOAD_1).iconst(0).s1(OP_BIPUSH, 99).op(OP_IASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_IALOAD).s1(OP_BIPUSH, 20).branch(OP_IF_ICMPEQ, "ri3")
    fail_ret(c, 15)
    c.label("ri3")
    # empty slice at from == to == src.length
    c.op(OP_ALOAD_0).iconst(5).iconst(5).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_ARRAYLENGTH).branch(OP_IFEQ, "ri4")
    fail_ret(c, 16)
    c.label("ri4")
    # zero-fill past end: [3, 7) -> [40, 50, 0, 0]
    c.op(OP_ALOAD_0).iconst(3).s1(OP_BIPUSH, 7).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(4).branch(OP_IF_ICMPEQ, "ri5")
    fail_ret(c, 17)
    c.label("ri5")
    for i, want in enumerate([40, 50, 0, 0]):
        c.op(OP_ALOAD_1).iconst(i).op(OP_IALOAD).s1(OP_BIPUSH, want).branch(OP_IF_ICMPEQ, f"ri_z{i}")
        fail_ret(c, 20 + i)
        c.label(f"ri_z{i}")
    # from == src.length, to == src.length + 2 -> [0, 0]
    c.op(OP_ALOAD_0).iconst(5).s1(OP_BIPUSH, 7).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "ri6")
    fail_ret(c, 24)
    c.label("ri6")
    c.op(OP_ALOAD_1).iconst(0).op(OP_IALOAD).op(OP_ALOAD_1).iconst(1).op(OP_IALOAD).op(OP_IOR).branch(OP_IFEQ, "ri7")
    fail_ret(c, 25)
    c.label("ri7")
    # byte[] src = {-128, -1, 0, 127}
    c.iconst(4).u1(OP_NEWARRAY, T_BYTE).op(OP_ASTORE_0)
    for i, v in enumerate([-128, -1, 0, 127]):
        c.op(OP_ALOAD_0).iconst(i).s1(OP_BIPUSH, v).op(OP_BASTORE)
    # copyOfRange(bsrc, 1, 6) -> [-1, 0, 127, 0, 0]
    c.op(OP_ALOAD_0).iconst(1).s1(OP_BIPUSH, 6).invokestatic("java/util/Arrays", "copyOfRange", "([BII)[B").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[B").branch(OP_IFNE, "rb1")
    fail_ret(c, 30)
    c.label("rb1")
    c.op(OP_ALOAD_1).instanceof("[Z").branch(OP_IFEQ, "rb2")
    fail_ret(c, 31)
    c.label("rb2")
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(5).branch(OP_IF_ICMPEQ, "rb3")
    fail_ret(c, 32)
    c.label("rb3")
    for i, want in enumerate([-1, 0, 127, 0, 0]):
        c.op(OP_ALOAD_1).iconst(i).op(OP_BALOAD).s1(OP_BIPUSH, want).branch(OP_IF_ICMPEQ, f"rb_e{i}")
        fail_ret(c, 33 + i)
        c.label(f"rb_e{i}")
    # byte[] independence & empty slice
    c.op(OP_ALOAD_1).iconst(0).s1(OP_BIPUSH, 5).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(1).op(OP_BALOAD).iconst(-1).branch(OP_IF_ICMPEQ, "rb4")
    fail_ret(c, 38)
    c.label("rb4")
    c.op(OP_ALOAD_0).iconst(4).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([BII)[B").op(OP_ARRAYLENGTH).branch(OP_IFEQ, "rb_ok")
    fail_ret(c, 39)
    c.label("rb_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysCopyOfRangeTest", "()I", 6, 2, c)

    # 7. wave12ErrorsCaught()I -> bitmask (1 << 20) - 1 = 1048575
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abc").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_ASTORE_1)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).s2(OP_SIPUSH, 2048).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.iconst(3).u1(OP_NEWARRAY, T_INT).op(OP_ASTORE_3)
    c.iconst(3).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 4)

    catch_bit(c, "ii_neg",
              lambda: c.op(OP_ALOAD_1).iconst(-1).iconst(5).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 0)
    catch_bit(c, "ii_gt",
              lambda: c.op(OP_ALOAD_1).iconst(4).iconst(5).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 1)
    catch_bit(c, "ij_neg",
              lambda: c.op(OP_ALOAD_1).iconst(-1).ldc_long(5).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 2)
    catch_bit(c, "ij_gt",
              lambda: c.op(OP_ALOAD_1).iconst(4).ldc_long(5).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 3)
    catch_bit(c, "ic_neg",
              lambda: c.op(OP_ALOAD_1).iconst(-1).ldc_int(ord('x')).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 4)
    catch_bit(c, "ic_gt",
              lambda: c.op(OP_ALOAD_1).iconst(4).ldc_int(ord('x')).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 5)
    catch_bit(c, "ii_oob_oom",
              lambda: c.op(OP_ALOAD_2).s2(OP_SIPUSH, 2049).iconst(1).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 6)
    catch_bit(c, "ii_oom",
              lambda: c.op(OP_ALOAD_2).iconst(0).iconst(1).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/OutOfMemoryError", 1 << 7)
    catch_bit(c, "ij_oom",
              lambda: c.op(OP_ALOAD_2).iconst(0).ldc_long(1).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/OutOfMemoryError", 1 << 8)
    catch_bit(c, "ic_oom",
              lambda: c.op(OP_ALOAD_2).iconst(0).ldc_int(ord('x')).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/OutOfMemoryError", 1 << 9)
    catch_bit(c, "cat_npe",
              lambda: c.ldc_str("abc").op(OP_ACONST_NULL).invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;").op(OP_POP),
              "java/lang/NullPointerException", 1 << 10)
    catch_bit(c, "ri_inv",
              lambda: c.op(OP_ALOAD_3).iconst(3).iconst(2).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_POP),
              "java/lang/IllegalArgumentException", 1 << 11)
    catch_bit(c, "ri_null_inv",
              lambda: c.op(OP_ACONST_NULL).iconst(2).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_POP),
              "java/lang/IllegalArgumentException", 1 << 12)
    catch_bit(c, "ri_npe",
              lambda: c.op(OP_ACONST_NULL).iconst(0).iconst(2).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_POP),
              "java/lang/NullPointerException", 1 << 13)
    catch_bit(c, "ri_neg",
              lambda: c.op(OP_ALOAD_3).iconst(-1).iconst(2).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_POP),
              "java/lang/ArrayIndexOutOfBoundsException", 1 << 14)
    catch_bit(c, "ri_gt",
              lambda: c.op(OP_ALOAD_3).iconst(4).iconst(5).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_POP),
              "java/lang/ArrayIndexOutOfBoundsException", 1 << 15)
    catch_bit(c, "rb_inv",
              lambda: c.u1(OP_ALOAD, 4).iconst(2).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([BII)[B").op(OP_POP),
              "java/lang/IllegalArgumentException", 1 << 16)
    catch_bit(c, "rb_npe",
              lambda: c.op(OP_ACONST_NULL).iconst(0).iconst(2).invokestatic("java/util/Arrays", "copyOfRange", "([BII)[B").op(OP_POP),
              "java/lang/NullPointerException", 1 << 17)
    catch_bit(c, "rb_neg",
              lambda: c.u1(OP_ALOAD, 4).iconst(-1).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([BII)[B").op(OP_POP),
              "java/lang/ArrayIndexOutOfBoundsException", 1 << 18)
    catch_bit(c, "rb_gt",
              lambda: c.u1(OP_ALOAD, 4).iconst(4).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([BII)[B").op(OP_POP),
              "java/lang/ArrayIndexOutOfBoundsException", 1 << 19)
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave12ErrorsCaught", "()I", 6, 5, c)

    # 8. wave12GcStress(I)I -> returns iters * (iters + 1) / 2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)   # sum = 0
    c.iconst(1).op(OP_ISTORE_2)   # i = 1
    c.label("loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "done")
    # StringBuilder insert(I/J/C) growing past 64B cap + concat + isEmpty + lastIndexOf
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("0123456789012345678901234567890123456789").invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(10).ldc_int(-2147483648).invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;")
    c.iconst(5).ldc_long(-9223372036854775808).invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;")
    c.iconst(0).ldc_int(0x20AC).invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("-end").invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;").op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).invokevirtual("java/lang/String", "isEmpty", "()Z").branch(OP_IFEQ, "gs1")
    fail_ret(c, -1)
    c.label("gs1")
    c.op(OP_ALOAD_3).ldc_int(ord('d')).invokevirtual("java/lang/String", "lastIndexOf", "(I)I").s1(OP_BIPUSH, 75).branch(OP_IF_ICMPEQ, "gs2")
    fail_ret(c, -2)
    c.label("gs2")
    # Arrays.copyOfRange([III)[I and ([BII)[B with zero-fill extension
    c.iconst(4).u1(OP_NEWARRAY, T_INT).op(OP_DUP).iconst(2).s1(OP_BIPUSH, 77).op(OP_IASTORE)
    c.iconst(1).s1(OP_BIPUSH, 10).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I")
    c.iconst(1).op(OP_IALOAD).s1(OP_BIPUSH, 77).branch(OP_IF_ICMPEQ, "gs3")
    fail_ret(c, -3)
    c.label("gs3")
    c.iconst(4).u1(OP_NEWARRAY, T_BYTE).op(OP_DUP).iconst(2).s1(OP_BIPUSH, -5).op(OP_BASTORE)
    c.iconst(1).s1(OP_BIPUSH, 12).invokestatic("java/util/Arrays", "copyOfRange", "([BII)[B")
    c.iconst(1).op(OP_BALOAD).s1(OP_BIPUSH, -5).branch(OP_IF_ICMPEQ, "gs4")
    fail_ret(c, -4)
    c.label("gs4")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "loop")
    c.label("done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave12GcStress", "(I)I", 8, 4, c)

    return cb.build()


def build_wave12_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 12."""
    cb = ClassBuilder("Wave12BadOps")

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("bad").iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertIntWithObjOff", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("bad")
    c.invokevirtual("java/lang/StringBuilder", "insert", "(II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertIntWithObjVal", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(IJ)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertLongWithIntVal", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("bad")
    c.invokevirtual("java/lang/StringBuilder", "insert", "(IC)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertCharWithObjVal", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringConcatWithNonString", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_str("x")
    c.invokevirtual("java/lang/String", "lastIndexOf", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfWithObj", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_BYTE).iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeIntOnByteArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_BOOLEAN).iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([BII)[B").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeByteOnBoolArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_INT).iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([BII)[B").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeByteOnIntArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_INT).ldc_str("x").iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeIntWithObjFrom", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_INT).iconst(0).ldc_str("x")
    c.invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeIntWithObjTo", "()V", 4, 0, c)

    return cb.build()


def build_wave13_test() -> bytes:
    """Wave 13: Arrays.copyOfRange([C/[S/[J/[Z/[Object;), String.indexOf(II)/lastIndexOf(String), StringBuilder.charAt(I)."""
    cb = ClassBuilder("Wave13Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    def emit_str_chars(c: CodeBuilder, chars: list[int]) -> None:
        emit_sb_chars(c, chars)
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def catch_bit(c: CodeBuilder, label: str, body_fn, exc_cls: str, bit: int) -> None:
        c.label(f"{label}_s")
        body_fn()
        c.label(f"{label}_e")
        c.branch(OP_GOTO, f"{label}_done")
        c.label(f"{label}_h")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"{label}_done")
        c.catch(f"{label}_s", f"{label}_e", f"{label}_h", exc_cls)

    # 1. copyOfRangeCharShortLongTest()I -> returns 1
    c = CodeBuilder(cb)
    # char[]
    c.iconst(4).u1(OP_NEWARRAY, T_CHAR).op(OP_ASTORE_0)
    for i, v in enumerate([ord('A'), 0x0000, 0x00E9, 0xFFFF]):
        c.op(OP_ALOAD_0).iconst(i).ldc_int(v).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(1).iconst(3).invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[C").branch(OP_IFNE, "cr_c_t")
    fail_ret(c, 10)
    c.label("cr_c_t")
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "cr_c1")
    fail_ret(c, 11)
    c.label("cr_c1")
    c.op(OP_ALOAD_1).iconst(0).op(OP_CALOAD).iconst(0).branch(OP_IF_ICMPEQ, "cr_c2")
    fail_ret(c, 12)
    c.label("cr_c2")
    c.op(OP_ALOAD_1).iconst(1).op(OP_CALOAD).ldc_int(0x00E9).branch(OP_IF_ICMPEQ, "cr_c3")
    fail_ret(c, 13)
    c.label("cr_c3")
    # extend past end -> zero fill
    c.op(OP_ALOAD_0).iconst(2).s1(OP_BIPUSH, 6).invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(4).branch(OP_IF_ICMPEQ, "cr_c4")
    fail_ret(c, 14)
    c.label("cr_c4")
    for i, v in enumerate([0x00E9, 0xFFFF, 0, 0]):
        c.op(OP_ALOAD_1).iconst(i).op(OP_CALOAD).ldc_int(v).branch(OP_IF_ICMPEQ, f"cr_ce{i}")
        fail_ret(c, 15 + i)
        c.label(f"cr_ce{i}")
    # from == len, empty & tail-extend
    c.op(OP_ALOAD_0).iconst(4).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_ARRAYLENGTH)
    c.branch(OP_IFEQ, "cr_c5")
    fail_ret(c, 19)
    c.label("cr_c5")
    c.op(OP_ALOAD_0).iconst(4).s1(OP_BIPUSH, 6).invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "cr_c6")
    fail_ret(c, 20)
    c.label("cr_c6")
    c.op(OP_ALOAD_1).iconst(0).op(OP_CALOAD).op(OP_ALOAD_1).iconst(1).op(OP_CALOAD).op(OP_IOR).branch(OP_IFEQ, "cr_s0")
    fail_ret(c, 21)

    # short[]
    c.label("cr_s0")
    c.iconst(4).u1(OP_NEWARRAY, T_SHORT).op(OP_ASTORE_0)
    for i, v in enumerate([-32768, -1, 0, 32767]):
        c.op(OP_ALOAD_0).iconst(i).ldc_int(v).op(OP_SASTORE)
    c.op(OP_ALOAD_0).iconst(1).iconst(3).invokestatic("java/util/Arrays", "copyOfRange", "([SII)[S").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[S").branch(OP_IFNE, "cr_s_t")
    fail_ret(c, 30)
    c.label("cr_s_t")
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "cr_s1")
    fail_ret(c, 31)
    c.label("cr_s1")
    c.op(OP_ALOAD_1).iconst(0).op(OP_SALOAD).iconst(-1).branch(OP_IF_ICMPEQ, "cr_s2")
    fail_ret(c, 32)
    c.label("cr_s2")
    c.op(OP_ALOAD_1).iconst(1).op(OP_SALOAD).branch(OP_IFEQ, "cr_s3")
    fail_ret(c, 33)
    c.label("cr_s3")
    c.op(OP_ALOAD_0).iconst(0).s1(OP_BIPUSH, 6).invokestatic("java/util/Arrays", "copyOfRange", "([SII)[S").op(OP_ASTORE_1)
    for i, v in enumerate([-32768, -1, 0, 32767, 0, 0]):
        c.op(OP_ALOAD_1).iconst(i).op(OP_SALOAD).ldc_int(v).branch(OP_IF_ICMPEQ, f"cr_se{i}")
        fail_ret(c, 34 + i)
        c.label(f"cr_se{i}")
    c.op(OP_ALOAD_0).iconst(4).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([SII)[S").op(OP_ARRAYLENGTH)
    c.branch(OP_IFEQ, "cr_j0")
    fail_ret(c, 40)

    # long[]
    c.label("cr_j0")
    c.iconst(4).u1(OP_NEWARRAY, T_LONG).op(OP_ASTORE_0)
    long_vals = [-9223372036854775808, -1, 42, 9223372036854775807]
    for i, v in enumerate(long_vals):
        c.op(OP_ALOAD_0).iconst(i).ldc_long(v).op(OP_LASTORE)
    c.op(OP_ALOAD_0).iconst(1).iconst(3).invokestatic("java/util/Arrays", "copyOfRange", "([JII)[J").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[J").branch(OP_IFNE, "cr_j_t")
    fail_ret(c, 50)
    c.label("cr_j_t")
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "cr_j1")
    fail_ret(c, 51)
    c.label("cr_j1")
    c.op(OP_ALOAD_1).iconst(0).op(OP_LALOAD).ldc_long(-1).op(OP_LCMP).branch(OP_IFEQ, "cr_j2")
    fail_ret(c, 52)
    c.label("cr_j2")
    c.op(OP_ALOAD_1).iconst(1).op(OP_LALOAD).ldc_long(42).op(OP_LCMP).branch(OP_IFEQ, "cr_j3")
    fail_ret(c, 53)
    c.label("cr_j3")
    c.op(OP_ALOAD_0).iconst(2).iconst(5).invokestatic("java/util/Arrays", "copyOfRange", "([JII)[J").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(3).branch(OP_IF_ICMPEQ, "cr_j4")
    fail_ret(c, 54)
    c.label("cr_j4")
    for i, v in enumerate([42, 9223372036854775807, 0]):
        c.op(OP_ALOAD_1).iconst(i).op(OP_LALOAD).ldc_long(v).op(OP_LCMP).branch(OP_IFEQ, f"cr_je{i}")
        fail_ret(c, 55 + i)
        c.label(f"cr_je{i}")
    c.op(OP_ALOAD_0).iconst(4).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([JII)[J").op(OP_ARRAYLENGTH)
    c.branch(OP_IFEQ, "cr_csl_ok")
    fail_ret(c, 58)
    c.label("cr_csl_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeCharShortLongTest", "()I", 6, 2, c)

    # 2. copyOfRangeBoolRefTest()I -> returns 1
    c = CodeBuilder(cb)
    # boolean[]
    c.iconst(3).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(3).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(1).iconst(2).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(2).iconst(1).op(OP_BASTORE)
    c.op(OP_ALOAD_0).iconst(0).iconst(5).invokestatic("java/util/Arrays", "copyOfRange", "([ZII)[Z").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[Z").branch(OP_IFNE, "cr_z_t")
    fail_ret(c, 10)
    c.label("cr_z_t")
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(5).branch(OP_IF_ICMPEQ, "cr_z1")
    fail_ret(c, 11)
    c.label("cr_z1")
    for i, v in enumerate([1, 0, 1, 0, 0]):
        c.op(OP_ALOAD_1).iconst(i).op(OP_BALOAD).iconst(v).branch(OP_IF_ICMPEQ, f"cr_ze{i}")
        fail_ret(c, 12 + i)
        c.label(f"cr_ze{i}")
    c.op(OP_ALOAD_0).iconst(1).iconst(2).invokestatic("java/util/Arrays", "copyOfRange", "([ZII)[Z").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(1).branch(OP_IF_ICMPEQ, "cr_z2")
    fail_ret(c, 17)
    c.label("cr_z2")
    c.op(OP_ALOAD_1).iconst(0).op(OP_BALOAD).branch(OP_IFEQ, "cr_z3")
    fail_ret(c, 18)
    c.label("cr_z3")
    c.op(OP_ALOAD_0).iconst(3).iconst(3).invokestatic("java/util/Arrays", "copyOfRange", "([ZII)[Z").op(OP_ARRAYLENGTH)
    c.branch(OP_IFEQ, "cr_r0")
    fail_ret(c, 19)

    # String[] component-type preservation + null tail
    c.label("cr_r0")
    c.iconst(3).anewarray("java/lang/String").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_str("alpha").op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(1).ldc_str("beta").op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(2).ldc_str("gamma").op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(1).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[Ljava/lang/String;").branch(OP_IFNE, "cr_r1")
    fail_ret(c, 30)
    c.label("cr_r1")
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(3).branch(OP_IF_ICMPEQ, "cr_r2")
    fail_ret(c, 31)
    c.label("cr_r2")
    c.op(OP_ALOAD_1).iconst(0).op(OP_AALOAD).ldc_str("beta").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "cr_r3")
    fail_ret(c, 32)
    c.label("cr_r3")
    c.op(OP_ALOAD_1).iconst(1).op(OP_AALOAD).ldc_str("gamma").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "cr_r4")
    fail_ret(c, 33)
    c.label("cr_r4")
    c.op(OP_ALOAD_1).iconst(2).op(OP_AALOAD).branch(OP_IFNULL, "cr_r5")
    fail_ret(c, 34)
    c.label("cr_r5")
    # Empty String[] -> tail-extended String[2]
    c.iconst(0).anewarray("java/lang/String").iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[Ljava/lang/String;").branch(OP_IFNE, "cr_r6")
    fail_ret(c, 35)
    c.label("cr_r6")
    c.op(OP_ALOAD_1).op(OP_ARRAYLENGTH).iconst(2).branch(OP_IF_ICMPEQ, "cr_r7")
    fail_ret(c, 36)
    c.label("cr_r7")
    c.op(OP_ALOAD_1).iconst(1).op(OP_AALOAD).branch(OP_IFNULL, "cr_r8")
    fail_ret(c, 37)
    c.label("cr_r8")
    # Derived[] preserves Derived[] component type and Base[] covariance
    c.iconst(2).anewarray("Derived").op(OP_ASTORE_0)
    c.new("Derived").op(OP_DUP).iconst(3).iconst(4).invokespecial("Derived", "<init>", "(II)V").op(OP_ASTORE_2)
    c.op(OP_ALOAD_0).iconst(0).op(OP_ALOAD_2).op(OP_AASTORE)
    c.op(OP_ALOAD_0).iconst(0).iconst(3).invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).instanceof("[LDerived;").branch(OP_IFNE, "cr_r9")
    fail_ret(c, 38)
    c.label("cr_r9")
    c.op(OP_ALOAD_1).instanceof("[LBase;").branch(OP_IFNE, "cr_r10")
    fail_ret(c, 39)
    c.label("cr_r10")
    c.op(OP_ALOAD_1).iconst(0).op(OP_AALOAD).op(OP_ALOAD_2).branch(OP_IF_ACMPEQ, "cr_r11")
    fail_ret(c, 40)
    c.label("cr_r11")
    c.op(OP_ALOAD_1).iconst(2).op(OP_AALOAD).branch(OP_IFNULL, "cr_br_ok")
    fail_ret(c, 41)
    c.label("cr_br_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeBoolRefTest", "()I", 6, 3, c)

    # 3. stringIndexOfFromTest()I -> returns 1
    c = CodeBuilder(cb)
    cases = [
        ("ababa", ord('a'), -5, 0),
        ("ababa", ord('a'), 0, 0),
        ("ababa", ord('a'), 1, 2),
        ("ababa", ord('a'), 3, 4),
        ("ababa", ord('a'), 5, -1),
        ("ababa", ord('a'), 100, -1),
        ("ababa", ord('z'), 0, -1),
        ("", ord('a'), 0, -1),
        ("", ord('a'), -1, -1),
        ("ab", -1, 0, -1),
        ("ab", 0x10000, 0, -1),
    ]
    for i, (s, ch, from_idx, want) in enumerate(cases):
        c.ldc_str(s).ldc_int(ch).ldc_int(from_idx).invokevirtual("java/lang/String", "indexOf", "(II)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"iof_{i}")
        fail_ret(c, 10 + i)
        c.label(f"iof_{i}")
    # MUTF-8 / UTF-16 code units
    emit_str_chars(c, [ord('a'), 0x0000, 0x00E9, 0x20AC, 0x0000, 0x00E9, ord('b')])
    c.op(OP_ASTORE_0)
    m_cases = [
        (0x0000, 0, 1),
        (0x0000, 2, 4),
        (0x00E9, 0, 2),
        (0x00E9, 3, 5),
        (0x20AC, 3, 3),
        (0x20AC, 4, -1),
    ]
    for i, (ch, from_idx, want) in enumerate(m_cases):
        c.op(OP_ALOAD_0).ldc_int(ch).ldc_int(from_idx).invokevirtual("java/lang/String", "indexOf", "(II)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"iofm_{i}")
        fail_ret(c, 30 + i)
        c.label(f"iofm_{i}")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringIndexOfFromTest", "()I", 6, 1, c)

    # 4. stringLastIndexOfStrTest()I -> returns 1
    c = CodeBuilder(cb)
    s_cases = [
        ("ababa", "aba", 2),
        ("ababa", "a", 4),
        ("ababa", "b", 3),
        ("ababa", "ababa", 0),
        ("ababa", "ababab", -1),
        ("ababa", "xyz", -1),
        ("ababa", "", 5),
        ("", "", 0),
        ("", "a", -1),
        ("aaa", "aa", 1),
    ]
    for i, (hay, needle, want) in enumerate(s_cases):
        c.ldc_str(hay).ldc_str(needle).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"lios_{i}")
        fail_ret(c, 10 + i)
        c.label(f"lios_{i}")
    emit_str_chars(c, [ord('x'), 0x0000, 0x00E9, 0x20AC, 0x0000, 0x00E9, 0x20AC, ord('y')])
    c.op(OP_ASTORE_0)
    # empty needle returns UTF-16 length (8), not byte length
    c.op(OP_ALOAD_0).ldc_str("").invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;)I")
    c.s1(OP_BIPUSH, 8).branch(OP_IF_ICMPEQ, "liosm_empty")
    fail_ret(c, 30)
    c.label("liosm_empty")
    m_s_cases = [
        ([0x0000, 0x00E9], 4),
        ([0x00E9, 0x20AC], 5),
        ([0x20AC, ord('y')], 6),
        ([ord('x'), 0x0000], 0),
        ([0x20AC, 0x00E9], -1),
    ]
    for i, (nchars, want) in enumerate(m_s_cases):
        c.op(OP_ALOAD_0)
        emit_str_chars(c, nchars)
        c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"liosm_{i}")
        fail_ret(c, 31 + i)
        c.label(f"liosm_{i}")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfStrTest", "()I", 6, 1, c)

    # 5. sbCharAtTest()I -> returns 1
    c = CodeBuilder(cb)
    chars = [ord('A'), 0x0000, 0x00E9, 0x20AC, 0xD83D, 0xDE00, 0xFFFF]
    emit_sb_chars(c, chars)
    c.op(OP_ASTORE_0)
    for i, ch in enumerate(chars):
        c.op(OP_ALOAD_0).iconst(i).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
        c.ldc_int(ch).branch(OP_IF_ICMPEQ, f"sbca_{i}")
        fail_ret(c, 10 + i)
        c.label(f"sbca_{i}")
    # After reverse, surrogate pair [0xD83D, 0xDE00] stays intact!
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "reverse", "()Ljava/lang/StringBuilder;").op(OP_POP)
    rev_chars = [0xFFFF, 0xD83D, 0xDE00, 0x20AC, 0x00E9, 0x0000, ord('A')]
    for i, ch in enumerate(rev_chars):
        c.op(OP_ALOAD_0).iconst(i).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
        c.ldc_int(ch).branch(OP_IF_ICMPEQ, f"sbcar_{i}")
        fail_ret(c, 20 + i)
        c.label(f"sbcar_{i}")
    # After setLength(9), chars 7 and 8 are NUL
    c.op(OP_ALOAD_0).s1(OP_BIPUSH, 9).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).s1(OP_BIPUSH, 7).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").branch(OP_IFEQ, "sbca_z1")
    fail_ret(c, 30)
    c.label("sbca_z1")
    c.op(OP_ALOAD_0).s1(OP_BIPUSH, 8).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").branch(OP_IFEQ, "sbca_ok")
    fail_ret(c, 31)
    c.label("sbca_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbCharAtTest", "()I", 6, 1, c)

    # 6. wave13ErrorsCaught()I -> returns (1 << 23) - 1 = 8388607
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    # char[]
    catch_bit(c, "e0", lambda: c.op(OP_ACONST_NULL).iconst(2).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_POP), "java/lang/IllegalArgumentException", 1 << 0)
    catch_bit(c, "e1", lambda: c.op(OP_ACONST_NULL).iconst(0).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_POP), "java/lang/NullPointerException", 1 << 1)
    catch_bit(c, "e2", lambda: c.iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(2).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_POP), "java/lang/IllegalArgumentException", 1 << 2)
    catch_bit(c, "e3", lambda: c.iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(-1).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_POP), "java/lang/ArrayIndexOutOfBoundsException", 1 << 3)
    catch_bit(c, "e4", lambda: c.iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(3).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_POP), "java/lang/ArrayIndexOutOfBoundsException", 1 << 4)
    # short[]
    catch_bit(c, "e5", lambda: c.op(OP_ACONST_NULL).iconst(2).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([SII)[S").op(OP_POP), "java/lang/IllegalArgumentException", 1 << 5)
    catch_bit(c, "e6", lambda: c.op(OP_ACONST_NULL).iconst(-1).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([SII)[S").op(OP_POP), "java/lang/NullPointerException", 1 << 6)
    catch_bit(c, "e7", lambda: c.iconst(2).u1(OP_NEWARRAY, T_SHORT).iconst(-1).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([SII)[S").op(OP_POP), "java/lang/ArrayIndexOutOfBoundsException", 1 << 7)
    # long[]
    catch_bit(c, "e8", lambda: c.op(OP_ACONST_NULL).iconst(2).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([JII)[J").op(OP_POP), "java/lang/IllegalArgumentException", 1 << 8)
    catch_bit(c, "e9", lambda: c.op(OP_ACONST_NULL).iconst(0).iconst(0).invokestatic("java/util/Arrays", "copyOfRange", "([JII)[J").op(OP_POP), "java/lang/NullPointerException", 1 << 9)
    catch_bit(c, "e10", lambda: c.iconst(2).u1(OP_NEWARRAY, T_LONG).iconst(3).iconst(5).invokestatic("java/util/Arrays", "copyOfRange", "([JII)[J").op(OP_POP), "java/lang/ArrayIndexOutOfBoundsException", 1 << 10)
    # boolean[]
    catch_bit(c, "e11", lambda: c.op(OP_ACONST_NULL).iconst(2).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([ZII)[Z").op(OP_POP), "java/lang/IllegalArgumentException", 1 << 11)
    catch_bit(c, "e12", lambda: c.op(OP_ACONST_NULL).iconst(0).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([ZII)[Z").op(OP_POP), "java/lang/NullPointerException", 1 << 12)
    catch_bit(c, "e13", lambda: c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).iconst(3).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([ZII)[Z").op(OP_POP), "java/lang/ArrayIndexOutOfBoundsException", 1 << 13)
    # Object[]
    catch_bit(c, "e14", lambda: c.op(OP_ACONST_NULL).iconst(2).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_POP), "java/lang/IllegalArgumentException", 1 << 14)
    catch_bit(c, "e15", lambda: c.op(OP_ACONST_NULL).iconst(0).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_POP), "java/lang/NullPointerException", 1 << 15)
    catch_bit(c, "e16", lambda: c.iconst(2).anewarray("java/lang/Object").iconst(-1).iconst(0).invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_POP), "java/lang/ArrayIndexOutOfBoundsException", 1 << 16)
    catch_bit(c, "e17", lambda: c.iconst(2).anewarray("java/lang/Object").iconst(3).iconst(3).invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_POP), "java/lang/ArrayIndexOutOfBoundsException", 1 << 17)
    # String.lastIndexOf(null)
    catch_bit(c, "e18", lambda: c.ldc_str("abc").op(OP_ACONST_NULL).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;)I").op(OP_POP), "java/lang/NullPointerException", 1 << 18)
    # StringBuilder.charAt OOB
    catch_bit(c, "e19", lambda: c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").iconst(0).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").op(OP_POP), "java/lang/StringIndexOutOfBoundsException", 1 << 19)
    catch_bit(c, "e20", lambda: c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").ldc_str("ab").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").iconst(-1).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").op(OP_POP), "java/lang/StringIndexOutOfBoundsException", 1 << 20)
    catch_bit(c, "e21", lambda: c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").ldc_str("ab").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").iconst(2).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").op(OP_POP), "java/lang/StringIndexOutOfBoundsException", 1 << 21)
    # Derived[] component type preserved: storing Base into copy throws ArrayStoreException
    catch_bit(
        c, "e22",
        lambda: (
            c.iconst(1).anewarray("Derived").iconst(0).iconst(2)
            .invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;")
            .iconst(0).new("Base").op(OP_DUP).iconst(1).invokespecial("Base", "<init>", "(I)V").op(OP_AASTORE)
        ),
        "java/lang/ArrayStoreException", 1 << 22,
    )
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave13ErrorsCaught", "()I", 6, 1, c)

    # 7. wave13GcStress(I)I -> returns sum 1..n (no Base/Derived dependency)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)  # sum
    c.iconst(1).op(OP_ISTORE_2)  # i
    c.label("gc_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "gc_done")
    # char[] / short[] / long[] / boolean[] / String[] copyOfRange churn
    c.iconst(4).u1(OP_NEWARRAY, T_CHAR).iconst(1).s1(OP_BIPUSH, 6)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_POP)
    c.iconst(4).u1(OP_NEWARRAY, T_SHORT).iconst(0).s1(OP_BIPUSH, 5)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([SII)[S").op(OP_POP)
    c.iconst(3).u1(OP_NEWARRAY, T_LONG).iconst(1).iconst(4)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([JII)[J").op(OP_POP)
    c.iconst(3).u1(OP_NEWARRAY, T_BOOLEAN).iconst(0).iconst(5)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([ZII)[Z").op(OP_POP)
    c.iconst(2).anewarray("java/lang/String").op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).iconst(0).ldc_str("ababa").op(OP_AASTORE)
    c.op(OP_ALOAD_3).iconst(0).iconst(4)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_POP)
    # String.indexOf(II) + lastIndexOf(String) + StringBuilder.charAt(I)
    c.ldc_str("ababa").ldc_int(ord('a')).iconst(1).invokevirtual("java/lang/String", "indexOf", "(II)I").op(OP_POP)
    c.ldc_str("ababa").ldc_str("aba").invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;)I").op(OP_POP)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("hi").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(1).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").op(OP_POP)
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "gc_loop")
    c.label("gc_done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave13GcStress", "(I)I", 6, 4, c)

    return cb.build()


def build_wave13_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 13."""
    cb = ClassBuilder("Wave13BadOps")

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_SHORT).iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeCharOnShortArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_CHAR).iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([SII)[S").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeShortOnCharArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_INT).iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([JII)[J").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeLongOnIntArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_BYTE).iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([ZII)[Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeBoolOnByteArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_INT).iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeRefOnIntArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeRefOnString", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_CHAR).ldc_str("x").iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([CII)[C").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeCharWithObjFrom", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_str("x").iconst(0)
    c.invokevirtual("java/lang/String", "indexOf", "(II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringIndexOfFromWithObjCh", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_int(ord('a')).ldc_str("x")
    c.invokevirtual("java/lang/String", "indexOf", "(II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringIndexOfFromWithObjFrom", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(1)
    c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfStrWithInt", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfStrWithNonStr", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("x").invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbCharAtWithObjIdx", "()V", 6, 0, c)

    return cb.build()


def build_wave14_test() -> bytes:
    """Wave 14: String.lastIndexOf(II)/indexOf(String,I), StringBuilder.setCharAt(IC)/substring(II), Arrays copyOf/copyOfRange refactor."""
    cb = ClassBuilder("Wave14Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    def emit_str_chars(c: CodeBuilder, chars: list[int]) -> None:
        emit_sb_chars(c, chars)
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def catch_bit(c: CodeBuilder, label: str, body_fn, exc_cls: str, bit: int) -> None:
        c.label(f"{label}_s")
        body_fn()
        c.label(f"{label}_e")
        c.branch(OP_GOTO, f"{label}_done")
        c.label(f"{label}_h")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"{label}_done")
        c.catch(f"{label}_s", f"{label}_e", f"{label}_h", exc_cls)

    # 1. stringLastIndexOfFromTest()I -> returns 1
    c = CodeBuilder(cb)
    c.ldc_str("ababa").op(OP_ASTORE_0)
    lio_cases = [
        (ord('a'), 4, 4),
        (ord('a'), 3, 2),
        (ord('a'), 1, 0),
        (ord('a'), 0, 0),
        (ord('a'), -1, -1),
        (ord('a'), 99, 4),
        (ord('b'), 2, 1),
        (ord('b'), 0, -1),
        (ord('z'), 4, -1),
        (0x10000, 4, -1),
        (-1, 4, -1),
    ]
    for i, (ch, from_idx, want) in enumerate(lio_cases):
        c.op(OP_ALOAD_0).ldc_int(ch).ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "lastIndexOf", "(II)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"lio_ok_{i}")
        fail_ret(c, 10 + i)
        c.label(f"lio_ok_{i}")
    # Empty string
    for i, from_idx in enumerate([0, 10, -1]):
        c.ldc_str("").ldc_int(ord('a')).ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "lastIndexOf", "(II)I")
        c.iconst(-1).branch(OP_IF_ICMPEQ, f"lio_emp_{i}")
        fail_ret(c, 30 + i)
        c.label(f"lio_emp_{i}")
    # MUTF-8 / UTF-16 code units: ['A', 0x0000, 0x00E9, 0xD83D, 0xDE00, 0x0000, 0x00E9]
    emit_str_chars(c, [ord('A'), 0x0000, 0x00E9, 0xD83D, 0xDE00, 0x0000, 0x00E9])
    c.op(OP_ASTORE_1)
    lio_u16_cases = [
        (0x0000, 6, 5),
        (0x0000, 4, 1),
        (0x0000, 0, -1),
        (0x00E9, 5, 2),
        (0x00E9, 6, 6),
        (0xD83D, 6, 3),
        (0xDE00, 3, -1),
        (0xDE00, 4, 4),
    ]
    for i, (ch, from_idx, want) in enumerate(lio_u16_cases):
        c.op(OP_ALOAD_1).ldc_int(ch).ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "lastIndexOf", "(II)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"lio_u16_{i}")
        fail_ret(c, 40 + i)
        c.label(f"lio_u16_{i}")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfFromTest", "()I", 6, 2, c)

    # 2. stringIndexOfStrFromTest()I -> returns 1
    c = CodeBuilder(cb)
    c.ldc_str("ababa").op(OP_ASTORE_0)
    io_cases = [
        ("aba", 0, 0),
        ("aba", -5, 0),
        ("aba", 1, 2),
        ("aba", 2, 2),
        ("aba", 3, -1),
        ("aba", 99, -1),
        ("z", 0, -1),
        ("abcdef", 0, -1),
        ("", -3, 0),
        ("", 0, 0),
        ("", 1, 1),
        ("", 5, 5),
        ("", 99, 5),
    ]
    for i, (needle, from_idx, want) in enumerate(io_cases):
        c.op(OP_ALOAD_0).ldc_str(needle).ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"io_ok_{i}")
        fail_ret(c, 10 + i)
        c.label(f"io_ok_{i}")
    # Empty haystack
    for i, (needle, from_idx, want) in enumerate([("", 0, 0), ("", -1, 0), ("", 5, 0), ("a", 0, -1)]):
        c.ldc_str("").ldc_str(needle).ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"io_emp_{i}")
        fail_ret(c, 30 + i)
        c.label(f"io_emp_{i}")
    # MUTF-8 / UTF-16 code units
    emit_str_chars(c, [ord('A'), 0x0000, 0x00E9, 0xD83D, 0xDE00, 0x0000, 0x00E9])
    c.op(OP_ASTORE_1)
    emit_str_chars(c, [0x0000, 0x00E9])
    c.op(OP_ASTORE_2)
    emit_str_chars(c, [0xD83D, 0xDE00])
    c.op(OP_ASTORE_3)
    for i, (loc, from_idx, want) in enumerate([
        (OP_ALOAD_2, 0, 1),
        (OP_ALOAD_2, 1, 1),
        (OP_ALOAD_2, 2, 5),
        (OP_ALOAD_2, 6, -1),
        (OP_ALOAD_3, 0, 3),
        (OP_ALOAD_3, 4, -1),
    ]):
        c.op(OP_ALOAD_1).op(loc).ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"io_u16_{i}")
        fail_ret(c, 40 + i)
        c.label(f"io_u16_{i}")
    emit_str_chars(c, [0x0000])
    c.op(OP_ASTORE_2)
    c.op(OP_ALOAD_1).op(OP_ALOAD_2).iconst(2)
    c.invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I")
    c.iconst(5).branch(OP_IF_ICMPEQ, "io_u16_nul")
    fail_ret(c, 46)
    c.label("io_u16_nul")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringIndexOfStrFromTest", "()I", 6, 4, c)

    # 3. sbSetCharAtTest()I -> returns 1
    c = CodeBuilder(cb)
    # Same-length 1->1
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abcd").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).ldc_int(ord('Z')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.op(OP_ALOAD_0).iconst(3).ldc_int(ord('W')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("ZbcW").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "sbsc_1")
    fail_ret(c, 10)
    c.label("sbsc_1")
    # Expand 1->2 (\u0000), 1->3 (0x4E2D), 2->3 (0xD83D), shrink 3->2 (0x00E9), 3->1 ('X'), 2->1 ('Y')
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abc").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_0)
    steps = [
        (1, 0x0000, [ord('a'), 0x0000, ord('c')]),
        (0, 0x4E2D, [0x4E2D, 0x0000, ord('c')]),
        (1, 0xD83D, [0x4E2D, 0xD83D, ord('c')]),
        (0, 0x00E9, [0x00E9, 0xD83D, ord('c')]),
        (1, ord('X'), [0x00E9, ord('X'), ord('c')]),
        (0, ord('Y'), [ord('Y'), ord('X'), ord('c')]),
    ]
    for si, (idx, new_ch, want_chars) in enumerate(steps):
        c.op(OP_ALOAD_0).iconst(idx).ldc_int(new_ch)
        c.invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
        c.iconst(3).branch(OP_IF_ICMPEQ, f"sbsc_len_{si}")
        fail_ret(c, 20 + si * 4)
        c.label(f"sbsc_len_{si}")
        for ci, wc in enumerate(want_chars):
            c.op(OP_ALOAD_0).iconst(ci).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
            c.ldc_int(wc).branch(OP_IF_ICMPEQ, f"sbsc_c_{si}_{ci}")
            fail_ret(c, 21 + si * 4 + ci)
            c.label(f"sbsc_c_{si}_{ci}")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("YXc").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "sbsc_grow")
    fail_ret(c, 49)
    # Trigger buffer reallocation via 1->3 expansions on 20-char ASCII builder
    c.label("sbsc_grow")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("aaaaaaaaaaaaaaaaaaaa").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_0)
    c.iconst(0).op(OP_ISTORE_1)
    c.label("sbsc_g_loop")
    c.op(OP_ILOAD_1).s1(OP_BIPUSH, 20).branch(OP_IF_ICMPGE, "sbsc_g_chk")
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).ldc_int(0x4E2D)
    c.invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.iinc(1, 1).branch(OP_GOTO, "sbsc_g_loop")
    c.label("sbsc_g_chk")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.s1(OP_BIPUSH, 20).branch(OP_IF_ICMPEQ, "sbsc_g_v")
    fail_ret(c, 50)
    c.label("sbsc_g_v")
    c.iconst(0).op(OP_ISTORE_1)
    c.label("sbsc_v_loop")
    c.op(OP_ILOAD_1).s1(OP_BIPUSH, 20).branch(OP_IF_ICMPGE, "sbsc_done")
    c.op(OP_ALOAD_0).op(OP_ILOAD_1).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(0x4E2D).branch(OP_IF_ICMPEQ, "sbsc_v_next")
    fail_ret(c, 51)
    c.label("sbsc_v_next")
    c.iinc(1, 1).branch(OP_GOTO, "sbsc_v_loop")
    c.label("sbsc_done")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbSetCharAtTest", "()I", 6, 2, c)

    # 4. sbSubstringTest()I -> returns 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("hello world").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).iconst(5).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("hello").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "sbsub_1")
    fail_ret(c, 10)
    c.label("sbsub_1")
    c.op(OP_ALOAD_0).s1(OP_BIPUSH, 6).s1(OP_BIPUSH, 11).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("world").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "sbsub_2")
    fail_ret(c, 11)
    c.label("sbsub_2")
    c.op(OP_ALOAD_0).iconst(3).iconst(3).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "sbsub_3")
    fail_ret(c, 12)
    c.label("sbsub_3")
    # Returned String is independent of subsequent StringBuilder mutation
    c.op(OP_ALOAD_0).iconst(0).s1(OP_BIPUSH, 11).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).iconst(0).ldc_int(ord('H')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.op(OP_ALOAD_1).ldc_str("hello world").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "sbsub_4")
    fail_ret(c, 13)
    c.label("sbsub_4")
    # Empty StringBuilder substring(0, 0)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).iconst(0).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "length", "()I")
    c.branch(OP_IFEQ, "sbsub_5")
    fail_ret(c, 14)
    c.label("sbsub_5")
    # MUTF-8 / UTF-16 code units: ['A', 0x0000, 0x00E9, 0xD83D, 0xDE00, 'Z']
    emit_sb_chars(c, [ord('A'), 0x0000, 0x00E9, 0xD83D, 0xDE00, ord('Z')])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).iconst(5).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/String", "length", "()I")
    c.iconst(4).branch(OP_IF_ICMPEQ, "sbsub_u1")
    fail_ret(c, 15)
    c.label("sbsub_u1")
    for ci, wc in enumerate([0x0000, 0x00E9, 0xD83D, 0xDE00]):
        c.op(OP_ALOAD_1).iconst(ci).invokevirtual("java/lang/String", "charAt", "(I)C")
        c.ldc_int(wc).branch(OP_IF_ICMPEQ, f"sbsub_uc_{ci}")
        fail_ret(c, 16 + ci)
        c.label(f"sbsub_uc_{ci}")
    c.op(OP_ALOAD_0).iconst(3).iconst(5).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C")
    c.ldc_int(0xD83D).branch(OP_IF_ICMPEQ, "sbsub_u2")
    fail_ret(c, 20)
    c.label("sbsub_u2")
    c.op(OP_ALOAD_1).iconst(1).invokevirtual("java/lang/String", "charAt", "(I)C")
    c.ldc_int(0xDE00).branch(OP_IF_ICMPEQ, "sbsub_u3")
    fail_ret(c, 21)
    c.label("sbsub_u3")
    c.op(OP_ALOAD_0).iconst(1).iconst(2).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C")
    c.branch(OP_IFEQ, "sbsub_done")
    fail_ret(c, 22)
    c.label("sbsub_done")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbSubstringTest", "()I", 6, 2, c)

    # 5. wave14ErrorsCaught()I -> returns 16383 (14 bits)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abc").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_1)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_2)

    catch_bit(c, "e0", lambda: c.ldc_str("abc").op(OP_ACONST_NULL).iconst(0).invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I").op(OP_POP),
              "java/lang/NullPointerException", 1 << 0)
    catch_bit(c, "e1", lambda: c.ldc_str("abc").op(OP_ACONST_NULL).iconst(-5).invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I").op(OP_POP),
              "java/lang/NullPointerException", 1 << 1)
    catch_bit(c, "e2", lambda: c.ldc_str("abc").op(OP_ACONST_NULL).s1(OP_BIPUSH, 99).invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I").op(OP_POP),
              "java/lang/NullPointerException", 1 << 2)
    catch_bit(c, "e3", lambda: c.op(OP_ALOAD_1).iconst(-1).ldc_int(ord('x')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V"),
              "java/lang/StringIndexOutOfBoundsException", 1 << 3)
    catch_bit(c, "e4", lambda: c.op(OP_ALOAD_1).iconst(3).ldc_int(ord('x')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V"),
              "java/lang/StringIndexOutOfBoundsException", 1 << 4)
    catch_bit(c, "e5", lambda: c.op(OP_ALOAD_2).iconst(0).ldc_int(ord('x')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V"),
              "java/lang/StringIndexOutOfBoundsException", 1 << 5)
    catch_bit(c, "e6", lambda: c.op(OP_ALOAD_1).iconst(-1).iconst(2).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 6)
    catch_bit(c, "e7", lambda: c.op(OP_ALOAD_1).iconst(2).iconst(1).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 7)
    catch_bit(c, "e8", lambda: c.op(OP_ALOAD_1).iconst(0).iconst(4).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 8)
    catch_bit(c, "e9", lambda: c.op(OP_ALOAD_1).iconst(1).iconst(-1).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 9)

    # Bit 10: setCharAt expanding at JVM_MAX_STRINGBUILDER_CAP (4096) throws OutOfMemoryError and preserves data
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_3)
    c.iconst(0).op(OP_ISTORE_1)
    c.label("cap_fill")
    c.op(OP_ILOAD_1).ldc_int(4096).branch(OP_IF_ICMPGE, "cap_same")
    c.op(OP_ALOAD_3).ldc_int(ord('a')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(1, 1).branch(OP_GOTO, "cap_fill")
    # Same-length replace at full cap succeeds
    c.label("cap_same")
    c.op(OP_ALOAD_3).ldc_int(4095).ldc_int(ord('Z')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.label("e10_s")
    c.op(OP_ALOAD_3).iconst(0).ldc_int(0x4E2D).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.label("e10_e")
    c.branch(OP_GOTO, "e10_done")
    c.label("e10_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_3).iconst(0).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord('a')).branch(OP_IF_ICMPNE, "e10_done")
    c.op(OP_ALOAD_3).ldc_int(4095).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord('Z')).branch(OP_IF_ICMPNE, "e10_done")
    c.op(OP_ILOAD_0).ldc_int(1 << 10).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e10_done")
    c.catch("e10_s", "e10_e", "e10_h", "java/lang/OutOfMemoryError")

    # Bits 11..13: Arrays.copyOf / copyOfRange regression checks after refactor
    catch_bit(c, "e11", lambda: c.op(OP_ACONST_NULL).iconst(2).iconst(1).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I").op(OP_POP),
              "java/lang/IllegalArgumentException", 1 << 11)
    catch_bit(c, "e12", lambda: c.op(OP_ACONST_NULL).iconst(-1).invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_POP),
              "java/lang/NullPointerException", 1 << 12)
    catch_bit(c, "e13", lambda: c.iconst(2).u1(OP_NEWARRAY, T_INT).iconst(-1).invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_POP),
              "java/lang/NegativeArraySizeException", 1 << 13)

    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave14ErrorsCaught", "()I", 6, 4, c)

    # 6. wave14GcStress(I)I -> returns n*(n+1)/2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)  # sum
    c.iconst(1).op(OP_ISTORE_2)  # i
    c.label("gc_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "gc_done")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("ab").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.ldc_int(0x00E9).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.ldc_str("cd").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).iconst(1).ldc_int(0x4E2D).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.op(OP_ALOAD_3).iconst(1).iconst(5).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("cd").iconst(0).invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I")
    c.iconst(2).branch(OP_IF_ICMPEQ, "gc_io_ok")
    fail_ret(c, -1)
    c.label("gc_io_ok")
    c.op(OP_ALOAD_3).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_int(0x4E2D).iconst(3).invokevirtual("java/lang/String", "lastIndexOf", "(II)I")
    c.iconst(1).branch(OP_IF_ICMPEQ, "gc_lio_ok")
    fail_ret(c, -2)
    c.label("gc_lio_ok")
    c.iconst(3).u1(OP_NEWARRAY, T_INT).op(OP_DUP).iconst(0).op(OP_ILOAD_2).op(OP_IASTORE)
    c.iconst(5).invokestatic("java/util/Arrays", "copyOf", "([II)[I")
    c.iconst(0).iconst(3).invokestatic("java/util/Arrays", "copyOfRange", "([III)[I")
    c.iconst(0).op(OP_IALOAD)
    c.op(OP_ILOAD_1).op(OP_IADD).op(OP_ISTORE_1)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).iconst(1).iconst(4).invokestatic("java/util/Arrays", "copyOfRange", "([JII)[J").op(OP_POP)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).iconst(3).invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_POP)
    c.iconst(2).anewarray("java/lang/String").iconst(1).iconst(3).invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_POP)
    c.iinc(2, 1).branch(OP_GOTO, "gc_loop")
    c.label("gc_done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave14GcStress", "(I)I", 8, 4, c)

    return cb.build()


def build_wave14_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 14."""
    cb = ClassBuilder("Wave14BadOps")

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_str("x").iconst(1)
    c.invokevirtual("java/lang/String", "lastIndexOf", "(II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfFromWithObjCh", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_int(ord('a')).ldc_str("x")
    c.invokevirtual("java/lang/String", "lastIndexOf", "(II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfFromWithObjFrom", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(1).iconst(0)
    c.invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringIndexOfStrFromWithIntStr", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").iconst(0)
    c.invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringIndexOfStrFromWithNonStr", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_str("a").ldc_str("x")
    c.invokevirtual("java/lang/String", "indexOf", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringIndexOfStrFromWithObjFrom", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("x").ldc_int(ord('a')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbSetCharAtWithObjIdx", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("a").invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbSetCharAtWithObjChar", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("x").iconst(1).invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbSubstringWithObjStart", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("x").invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbSubstringWithObjEnd", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_LONG).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOf", "([II)[I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfIntOnLongArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_BYTE).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOf", "([ZI)[Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfBoolOnByteArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(3).u1(OP_NEWARRAY, T_CHAR).iconst(0).iconst(2)
    c.invokestatic("java/util/Arrays", "copyOfRange", "([Ljava/lang/Object;II)[Ljava/lang/Object;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "copyOfRangeRefOnCharArray", "()V", 4, 0, c)

    return cb.build()


def build_dummy_char_seq() -> bytes:
    """User class implementing java/lang/CharSequence (unsupported by String.contains)."""
    cb = ClassBuilder("DummyCharSeq", interfaces=["java/lang/CharSequence"])
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "()V", 1, 1, c)
    return cb.build()


def build_wave15_test() -> bytes:
    """Wave 15: String.lastIndexOf(String,I)/contains(CharSequence), StringBuilder.insert(IZ)/substring(I)."""
    cb = ClassBuilder("Wave15Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    def emit_str_chars(c: CodeBuilder, chars: list[int]) -> None:
        emit_sb_chars(c, chars)
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def catch_bit(c: CodeBuilder, label: str, body_fn, exc_cls: str, bit: int) -> None:
        c.label(f"{label}_s")
        body_fn()
        c.label(f"{label}_e")
        c.branch(OP_GOTO, f"{label}_done")
        c.label(f"{label}_h")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"{label}_done")
        c.catch(f"{label}_s", f"{label}_e", f"{label}_h", exc_cls)

    def check_str_eq(c: CodeBuilder, expected: str, ok_label: str, fail_code: int) -> None:
        c.ldc_str(expected).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFNE, ok_label)
        fail_ret(c, fail_code)
        c.label(ok_label)

    # 1. stringLastIndexOfStrFromTest()I -> returns 1
    c = CodeBuilder(cb)
    c.ldc_str("aaaa").op(OP_ASTORE_0)
    cases = [
        ("aa", 99, 2),
        ("aa", 3, 2),
        ("aa", 2, 2),
        ("aa", 1, 1),
        ("aa", 0, 0),
        ("aa", -1, -1),
        ("aa", 0x7FFFFFFF, 2),
        ("aa", -0x80000000, -1),
        ("aaaaa", 4, -1),
        ("b", 4, -1),
        ("", 99, 4),
        ("", 4, 4),
        ("", 2, 2),
        ("", 0, 0),
        ("", -1, -1),
        ("", -0x80000000, -1),
        ("", 0x7FFFFFFF, 4),
    ]
    for i, (needle, from_idx, want) in enumerate(cases):
        c.op(OP_ALOAD_0).ldc_str(needle).ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"lio1_{i}")
        fail_ret(c, 10 + i)
        c.label(f"lio1_{i}")

    c.ldc_str("ababa").op(OP_ASTORE_0)
    cases2 = [
        ("aba", 4, 2),
        ("aba", 2, 2),
        ("aba", 1, 0),
        ("aba", 0, 0),
        ("aba", -1, -1),
        ("ababa", 0, 0),
        ("ababa", -1, -1),
    ]
    for i, (needle, from_idx, want) in enumerate(cases2):
        c.op(OP_ALOAD_0).ldc_str(needle).ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"lio2_{i}")
        fail_ret(c, 40 + i)
        c.label(f"lio2_{i}")

    for i, (from_idx, want) in enumerate([(0, 0), (5, 0), (-1, -1)]):
        c.ldc_str("").ldc_str("").ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"lioe_{i}")
        fail_ret(c, 50 + i)
        c.label(f"lioe_{i}")

    # MUTF-8 / UTF-16 code units: ['A', 0x0000, 0x00E9, 0xD83D, 0xDE00, 0x0000, 0x00E9, 0x4E2D]
    emit_str_chars(c, [ord('A'), 0x0000, 0x00E9, 0xD83D, 0xDE00, 0x0000, 0x00E9, 0x4E2D])
    c.op(OP_ASTORE_1)
    emit_str_chars(c, [0x0000, 0x00E9])
    c.op(OP_ASTORE_2)
    u16_cases = [
        (7, 5), (5, 5), (4, 1), (1, 1), (0, -1), (-1, -1),
    ]
    for i, (from_idx, want) in enumerate(u16_cases):
        c.op(OP_ALOAD_1).op(OP_ALOAD_2).ldc_int(from_idx)
        c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
        c.ldc_int(want).branch(OP_IF_ICMPEQ, f"liou_{i}")
        fail_ret(c, 60 + i)
        c.label(f"liou_{i}")

    emit_str_chars(c, [0xD83D])
    c.op(OP_ASTORE_3)
    c.op(OP_ALOAD_1).op(OP_ALOAD_3).iconst(7).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.iconst(3).branch(OP_IF_ICMPEQ, "liou_hi1")
    fail_ret(c, 70)
    c.label("liou_hi1")
    c.op(OP_ALOAD_1).op(OP_ALOAD_3).iconst(2).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.iconst(-1).branch(OP_IF_ICMPEQ, "liou_hi2")
    fail_ret(c, 71)
    c.label("liou_hi2")

    emit_str_chars(c, [0xDE00])
    c.op(OP_ASTORE_3)
    c.op(OP_ALOAD_1).op(OP_ALOAD_3).iconst(7).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.iconst(4).branch(OP_IF_ICMPEQ, "liou_lo1")
    fail_ret(c, 72)
    c.label("liou_lo1")
    c.op(OP_ALOAD_1).op(OP_ALOAD_3).iconst(3).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.iconst(-1).branch(OP_IF_ICMPEQ, "liou_lo2")
    fail_ret(c, 73)
    c.label("liou_lo2")

    emit_str_chars(c, [0x4E2D])
    c.op(OP_ASTORE_3)
    c.op(OP_ALOAD_1).op(OP_ALOAD_3).iconst(7).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.ldc_int(7).branch(OP_IF_ICMPEQ, "liou_cjk1")
    fail_ret(c, 74)
    c.label("liou_cjk1")
    c.op(OP_ALOAD_1).op(OP_ALOAD_3).ldc_int(6).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.iconst(-1).branch(OP_IF_ICMPEQ, "liou_cjk2")
    fail_ret(c, 75)
    c.label("liou_cjk2")

    c.op(OP_ALOAD_1).ldc_str("").ldc_int(100).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.ldc_int(8).branch(OP_IF_ICMPEQ, "liou_e1")
    fail_ret(c, 76)
    c.label("liou_e1")
    c.op(OP_ALOAD_1).ldc_str("").iconst(5).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.iconst(5).branch(OP_IF_ICMPEQ, "liou_e2")
    fail_ret(c, 77)
    c.label("liou_e2")
    c.op(OP_ALOAD_1).ldc_str("").iconst(-1).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.iconst(-1).branch(OP_IF_ICMPEQ, "liou_e3")
    fail_ret(c, 78)
    c.label("liou_e3")

    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfStrFromTest", "()I", 6, 4, c)

    # 2. stringContainsTest()I -> returns 1
    c = CodeBuilder(cb)
    c.ldc_str("hello world").op(OP_ASTORE_0)
    str_cases = [
        ("world", 1),
        ("hello", 1),
        ("lo wo", 1),
        ("", 1),
        ("xyz", 0),
        ("hello world!", 0),
    ]
    for i, (needle, want) in enumerate(str_cases):
        c.op(OP_ALOAD_0).ldc_str(needle)
        c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
        c.iconst(want).branch(OP_IF_ICMPEQ, f"cnts_{i}")
        fail_ret(c, 10 + i)
        c.label(f"cnts_{i}")

    sb_cases = [
        ("lo wo", 1),
        ("hello world", 1),
        ("", 1),
        ("missing", 0),
    ]
    for i, (needle, want) in enumerate(sb_cases):
        c.op(OP_ALOAD_0)
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        if needle:
            c.ldc_str(needle).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
        c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
        c.iconst(want).branch(OP_IF_ICMPEQ, f"cntsb_{i}")
        fail_ret(c, 20 + i)
        c.label(f"cntsb_{i}")

    # Empty haystack checks
    c.ldc_str("").ldc_str("").invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "cnt_ee1")
    fail_ret(c, 30)
    c.label("cnt_ee1")
    c.ldc_str("").ldc_str("a").invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(0).branch(OP_IF_ICMPEQ, "cnt_ee2")
    fail_ret(c, 31)
    c.label("cnt_ee2")
    c.ldc_str("").new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "cnt_ee3")
    fail_ret(c, 32)
    c.label("cnt_ee3")
    c.ldc_str("").new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("x").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(0).branch(OP_IF_ICMPEQ, "cnt_ee4")
    fail_ret(c, 33)
    c.label("cnt_ee4")

    # MUTF-8 / UTF-16 code units with String and StringBuilder needles
    emit_str_chars(c, [ord('A'), 0x0000, 0x00E9, 0xD83D, 0xDE00, 0x4E2D])
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_1)
    emit_str_chars(c, [0x0000, 0x00E9])
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "cnt_u1")
    fail_ret(c, 40)
    c.label("cnt_u1")

    c.op(OP_ALOAD_1)
    emit_sb_chars(c, [0x0000, 0x00E9])
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "cnt_u2")
    fail_ret(c, 41)
    c.label("cnt_u2")

    c.op(OP_ALOAD_1)
    emit_sb_chars(c, [0xD83D])
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "cnt_u3")
    fail_ret(c, 42)
    c.label("cnt_u3")

    c.op(OP_ALOAD_1)
    emit_sb_chars(c, [0xDE00, 0x4E2D])
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "cnt_u4")
    fail_ret(c, 43)
    c.label("cnt_u4")

    c.op(OP_ALOAD_1)
    emit_sb_chars(c, [0x00E9, 0x4E2D])
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(0).branch(OP_IF_ICMPEQ, "cnt_u5")
    fail_ret(c, 44)
    c.label("cnt_u5")

    # instanceof java/lang/CharSequence checks
    c.op(OP_ALOAD_0).instanceof("java/lang/CharSequence").iconst(1).branch(OP_IF_ICMPEQ, "cnt_io1")
    fail_ret(c, 50)
    c.label("cnt_io1")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.instanceof("java/lang/CharSequence").iconst(1).branch(OP_IF_ICMPEQ, "cnt_io2")
    fail_ret(c, 51)
    c.label("cnt_io2")
    c.iconst(1).u1(OP_NEWARRAY, T_INT)
    c.instanceof("java/lang/CharSequence").iconst(0).branch(OP_IF_ICMPEQ, "cnt_io3")
    fail_ret(c, 52)
    c.label("cnt_io3")

    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringContainsTest", "()I", 8, 4, c)

    # 3. sbInsertBoolTest()I -> returns 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("[]").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).iconst(1).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "insb_id1")
    fail_ret(c, 10)
    c.label("insb_id1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    check_str_eq(c, "[true]", "insb_ok1", 11)

    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("[]").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(1).iconst(0).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;")
    c.iconst(0).iconst(2).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;")
    c.ldc_int(11).iconst(0).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    check_str_eq(c, "true[false]false", "insb_ok2", 12)

    # Empty StringBuilder
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).iconst(0).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    check_str_eq(c, "false", "insb_ok3", 13)

    # MUTF-8 code-unit offset: ['A', 0x0000, 0x4E2D] insert(2, false) -> "A\0false\u4E2D"
    emit_sb_chars(c, [ord('A'), 0x0000, 0x4E2D])
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).iconst(2).iconst(0).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(8).branch(OP_IF_ICMPEQ, "insb_u_len")
    fail_ret(c, 20)
    c.label("insb_u_len")
    for idx, ch in [(0, ord('A')), (1, 0x0000), (2, ord('f')), (6, ord('e')), (7, 0x4E2D)]:
        c.op(OP_ALOAD_1).ldc_int(idx).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
        c.ldc_int(ch).branch(OP_IF_ICMPEQ, f"insb_uc_{idx}")
        fail_ret(c, 21 + idx)
        c.label(f"insb_uc_{idx}")

    # Exact cap boundary: 2046 x \u0000 (4092 B) + "true" (4 B) == 4096 B (2050 UTF-16 units) succeeds.
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).ldc_int(2046).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_2).iconst(1).iconst(1).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_2).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(2050).branch(OP_IF_ICMPEQ, "insb_cap_ok")
    fail_ret(c, 30)
    c.label("insb_cap_ok")

    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertBoolTest", "()I", 6, 4, c)

    # 4. sbSubstring1Test()I -> returns 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abcdef").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;")
    c.op(OP_ASTORE_1)
    # Must be a String (not the StringBuilder itself).
    c.op(OP_ALOAD_1).instanceof("java/lang/String").iconst(1).branch(OP_IF_ICMPEQ, "sbsub_inst1")
    fail_ret(c, 10)
    c.label("sbsub_inst1")
    c.op(OP_ALOAD_1).op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "sbsub_diff")
    fail_ret(c, 11)
    c.label("sbsub_diff")
    # Mutating StringBuilder must not affect substring(0) result.
    c.op(OP_ALOAD_0).iconst(0).ldc_int(ord('Z')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.op(OP_ALOAD_0).ldc_str("!").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_1)
    check_str_eq(c, "abcdef", "sbsub_ok1", 12)

    c.op(OP_ALOAD_0).iconst(3).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;")
    check_str_eq(c, "def!", "sbsub_ok2", 13)
    c.op(OP_ALOAD_0).ldc_int(7).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;")
    check_str_eq(c, "", "sbsub_ok3", 14)

    # Empty StringBuilder.substring(0) -> fresh empty String
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;")
    c.op(OP_DUP).instanceof("java/lang/String").iconst(1).branch(OP_IF_ICMPEQ, "sbsub_emp_inst")
    fail_ret(c, 15)
    c.label("sbsub_emp_inst")
    check_str_eq(c, "", "sbsub_emp_eq", 16)

    # MUTF-8 / UTF-16 code units: ['A', 0x0000, 0x00E9, 0xD83D, 0xDE00, 0x4E2D]
    emit_sb_chars(c, [ord('A'), 0x0000, 0x00E9, 0xD83D, 0xDE00, 0x4E2D])
    c.op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).iconst(2).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;")
    emit_str_chars(c, [0x00E9, 0xD83D, 0xDE00, 0x4E2D])
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "sbsub_u1")
    fail_ret(c, 20)
    c.label("sbsub_u1")
    c.op(OP_ALOAD_2).iconst(4).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;")
    emit_str_chars(c, [0xDE00, 0x4E2D])
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "sbsub_u2")
    fail_ret(c, 21)
    c.label("sbsub_u2")

    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbSubstring1Test", "()I", 6, 4, c)

    # 5. wave15ErrorsCaught()I -> returns 8191 (bits 0..12)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)

    # Prepare full 4096-byte SB (2048 x \u0000 in MUTF-8 = 4096 bytes) in local 1,
    # 4093-byte SB (2046 x \u0000 + 'a') in local 2, 4092-byte SB (2046 x \u0000) in local 3.
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).ldc_int(2048).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")

    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).ldc_int(2046).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_2).ldc_int(ord('a')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;").op(OP_POP)

    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).ldc_int(2046).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")

    catch_bit(c, "e0", lambda: c.ldc_str("abc").op(OP_ACONST_NULL).iconst(0).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I").op(OP_POP),
              "java/lang/NullPointerException", 1 << 0)
    catch_bit(c, "e1", lambda: c.ldc_str("abc").op(OP_ACONST_NULL).iconst(-1).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I").op(OP_POP),
              "java/lang/NullPointerException", 1 << 1)
    catch_bit(c, "e2", lambda: c.ldc_str("abc").op(OP_ACONST_NULL).ldc_int(999).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I").op(OP_POP),
              "java/lang/NullPointerException", 1 << 2)
    catch_bit(c, "e3", lambda: c.ldc_str("abc").op(OP_ACONST_NULL).invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z").op(OP_POP),
              "java/lang/NullPointerException", 1 << 3)
    catch_bit(c, "e4", lambda: c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").ldc_str("ab").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").iconst(-1).iconst(1).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 4)
    catch_bit(c, "e5", lambda: c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").ldc_str("ab").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").iconst(3).iconst(0).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 5)
    # Bounds checked BEFORE JVM_MAX_STRINGBUILDER_CAP (4096).
    catch_bit(c, "e6", lambda: c.op(OP_ALOAD_1).iconst(-1).iconst(1).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 6)
    catch_bit(c, "e7", lambda: c.op(OP_ALOAD_1).ldc_int(2049).iconst(0).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 7)
    # Exact cap overflow: 4093 + 4 = 4097 > 4096; 4092 + 5 = 4097 > 4096.
    catch_bit(c, "e8", lambda: c.op(OP_ALOAD_2).iconst(1).iconst(1).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/OutOfMemoryError", 1 << 8)
    catch_bit(c, "e9", lambda: c.op(OP_ALOAD_3).iconst(1).iconst(0).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP),
              "java/lang/OutOfMemoryError", 1 << 9)
    catch_bit(c, "e10", lambda: c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").ldc_str("ab").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").iconst(-1).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 10)
    catch_bit(c, "e11", lambda: c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").ldc_str("ab").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").iconst(3).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 11)
    catch_bit(c, "e12", lambda: c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").iconst(1).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;").op(OP_POP),
              "java/lang/StringIndexOutOfBoundsException", 1 << 12)

    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave15ErrorsCaught", "()I", 6, 4, c)

    # 6. wave15GcStress(I)I -> returns n*(n+1)/2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)  # sum
    c.iconst(1).op(OP_ISTORE_2)  # i
    c.label("gc_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "gc_done")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("xx").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.iconst(1).iconst(1).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;")
    c.iconst(0).iconst(0).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_3)
    # local 3 holds "falsextruex"
    c.op(OP_ALOAD_3).iconst(5).invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;")
    c.ldc_str("true").iconst(3).invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I")
    c.iconst(1).branch(OP_IF_ICMPEQ, "gc_lio_ok")
    fail_ret(c, -1)
    c.label("gc_lio_ok")
    c.op(OP_ALOAD_3).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("xtrue").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "gc_cnt_ok")
    fail_ret(c, -2)
    c.label("gc_cnt_ok")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1).branch(OP_GOTO, "gc_loop")
    c.label("gc_done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave15GcStress", "(I)I", 8, 4, c)

    return cb.build()


def build_wave15_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 15."""
    cb = ClassBuilder("Wave15BadOps")

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(1).iconst(0)
    c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfStrFromWithIntStr", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").iconst(0)
    c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfStrFromWithNonStr", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_str("a").ldc_str("x")
    c.invokevirtual("java/lang/String", "lastIndexOf", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringLastIndexOfStrFromWithObjFrom", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(42)
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringContainsWithIntArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(1).u1(OP_NEWARRAY, T_INT)
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringContainsWithObjectArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").new("DummyCharSeq").op(OP_DUP).invokespecial("DummyCharSeq", "<init>", "()V")
    c.invokevirtual("java/lang/String", "contains", "(Ljava/lang/CharSequence;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringContainsWithUnsupportedCharSeq", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("x").iconst(1).invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertBoolWithObjOffset", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("true").invokevirtual("java/lang/StringBuilder", "insert", "(IZ)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertBoolWithObjBool", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("x").invokevirtual("java/lang/StringBuilder", "substring", "(I)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbSubstring1WithObjStart", "()V", 4, 0, c)

    return cb.build()


def build_wave16_test() -> bytes:
    """Wave 16: StringBuilder.append(Z), String.valueOf(Z/C), String.equalsIgnoreCase(String)."""
    cb = ClassBuilder("Wave16Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    def emit_str_chars(c: CodeBuilder, chars: list[int]) -> None:
        emit_sb_chars(c, chars)
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def check_str_eq(c: CodeBuilder, expected: str, ok_label: str, fail_code: int) -> None:
        c.ldc_str(expected).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFNE, ok_label)
        fail_ret(c, fail_code)
        c.label(ok_label)

    # 1. sbAppendBoolTest()I -> returns 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "sbz_id1")
    fail_ret(c, 1)
    c.label("sbz_id1")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;")
    c.ldc_int(42).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;")
    c.iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    check_str_eq(c, "truefalsetruefalse", "sbz_ok1", 2)
    # Exact MUTF-8 byte cap fits: \u0000 is 2 bytes, so after setLength(0):
    # setLength(2046) = 4092 B + "true"(4 B) = 4096 B (len 2050);
    # setLength(2045) + 'a'(1 B) = 4091 B + "false"(5 B) = 4096 B (len 2051).
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).ldc_int(2046).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).iconst(1).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(2050).branch(OP_IF_ICMPEQ, "sbz_cap1")
    fail_ret(c, 3)
    c.label("sbz_cap1")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).ldc_int(2045).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).ldc_int(ord('a')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(2051).branch(OP_IF_ICMPEQ, "sbz_cap2")
    fail_ret(c, 4)
    c.label("sbz_cap2")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendBoolTest", "()I", 4, 1, c)

    # 2. stringValueOfBoolTest()I -> returns 1
    c = CodeBuilder(cb)
    for i, (val, want) in enumerate([(1, "true"), (0, "false"), (7, "true"), (-1, "true")]):
        c.ldc_int(val).invokestatic("java/lang/String", "valueOf", "(Z)Ljava/lang/String;")
        check_str_eq(c, want, f"svz_{i}", 10 + i)
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringValueOfBoolTest", "()I", 3, 0, c)

    # 3. stringEqualsIgnoreCaseTest()I -> returns 1
    c = CodeBuilder(cb)
    c.ldc_str("AbC").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "eic_self")
    fail_ret(c, 1)
    c.label("eic_self")
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z")
    c.branch(OP_IFEQ, "eic_null")
    fail_ret(c, 2)
    c.label("eic_null")
    str_cases = [
        ("", "", 1),
        ("", "a", 0),
        ("a", "", 0),
        ("AbC", "aBc", 1),
        ("AbC", "aBcD", 0),
        ("AZaz", "azAZ", 1),
        ("@[", "`{", 0),
    ]
    for i, (a, b, want) in enumerate(str_cases):
        c.ldc_str(a).ldc_str(b).invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z")
        c.iconst(want).branch(OP_IF_ICMPEQ, f"eic_{i}")
        fail_ret(c, 10 + i)
        c.label(f"eic_{i}")
    # Non-ASCII MUTF-8 preserves code-unit equality while ASCII A-Z/a-z folds.
    emit_str_chars(c, [0x00E9, ord('A'), 0x0000, ord('z'), 0x4E2D])
    c.op(OP_ASTORE_1)
    emit_str_chars(c, [0x00E9, ord('a'), 0x0000, ord('Z'), 0x4E2D])
    c.op(OP_ASTORE_2)
    c.op(OP_ALOAD_1).op(OP_ALOAD_2).invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "eic_mu1")
    fail_ret(c, 30)
    c.label("eic_mu1")
    emit_str_chars(c, [0x00E9])
    emit_str_chars(c, [0x00C9])
    c.invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z")
    c.branch(OP_IFEQ, "eic_mu2")
    fail_ret(c, 31)
    c.label("eic_mu2")
    c.iconst(0).invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;")
    c.op(OP_DUP).ldc_str("").invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z")
    c.branch(OP_IFEQ, "eic_n0")
    fail_ret(c, 32)
    c.label("eic_n0")
    c.iconst(0).invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "eic_n1")
    fail_ret(c, 33)
    c.label("eic_n1")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringEqualsIgnoreCaseTest", "()I", 6, 3, c)

    # 4. stringValueOfCharTest()I -> returns 1
    c = CodeBuilder(cb)
    chars = [0x0000, ord('A'), 0x007F, 0x0080, 0x00E9, 0x07FF, 0x0800, 0x4E2D, 0xD83D, 0xFFFF]
    for i, ch in enumerate(chars):
        c.ldc_int(ch).invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;")
        c.op(OP_DUP).invokevirtual("java/lang/String", "length", "()I")
        c.iconst(1).branch(OP_IF_ICMPEQ, f"svcl_{i}")
        fail_ret(c, 10 + i)
        c.label(f"svcl_{i}")
        c.iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C")
        c.ldc_int(ch).branch(OP_IF_ICMPEQ, f"svcc_{i}")
        fail_ret(c, 30 + i)
        c.label(f"svcc_{i}")
    # Verify \u0000 matches StringBuilder.append('\0').toString() (0xC0 0x80).
    c.iconst(0).invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;")
    emit_str_chars(c, [0x0000])
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "svc_nul")
    fail_ret(c, 50)
    c.label("svc_nul")
    # High bits above 16 bits are masked with & 0xFFFF.
    c.ldc_int(0x10041).invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;")
    check_str_eq(c, "A", "svc_mask", 51)
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringValueOfCharTest", "()I", 4, 0, c)

    # 5. wave16ErrorsCaught()I -> returns 3
    # MUTF-8 \u0000 is 2 bytes: setLength(2046) + 'a' = 4093 B (len 2047); + "true"(4 B) overflows 4096 B.
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_DUP).ldc_int(2046).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_DUP).ldc_int(ord('a')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ASTORE_1)
    c.label("e0_s")
    c.op(OP_ALOAD_1).iconst(1).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("e0_e")
    c.branch(OP_GOTO, "e0_d")
    c.label("e0_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(2047).branch(OP_IF_ICMPNE, "e0_d")
    c.op(OP_ILOAD_0).iconst(1).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e0_d")
    c.catch("e0_s", "e0_e", "e0_h", "java/lang/OutOfMemoryError")

    # setLength(2046) = 4092 B (len 2046); + "false"(5 B) overflows 4096 B.
    c.op(OP_ALOAD_1).ldc_int(2046).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.label("e1_s")
    c.op(OP_ALOAD_1).iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("e1_e")
    c.branch(OP_GOTO, "e1_d")
    c.label("e1_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(2046).branch(OP_IF_ICMPNE, "e1_d")
    c.op(OP_ILOAD_0).iconst(2).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e1_d")
    c.catch("e1_s", "e1_e", "e1_h", "java/lang/OutOfMemoryError")
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave16ErrorsCaught", "()I", 4, 2, c)

    # 6. nullCharString()Ljava/lang/String; -> raw MUTF-8 0xC0 0x80 check from host C
    c = CodeBuilder(cb)
    c.iconst(0).invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;").op(OP_ARETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "nullCharString", "()Ljava/lang/String;", 1, 0, c)

    # 7. wave16GcStress(I)I -> returns n*(n+1)/2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)
    c.iconst(1).op(OP_ISTORE_2)
    c.label("gc_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "gc_done")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(1).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;")
    c.iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;")
    c.iconst(0).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("TRUEfalse").iconst(0).invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "gc_ok1")
    fail_ret(c, -1)
    c.label("gc_ok1")
    c.iconst(1).invokestatic("java/lang/String", "valueOf", "(Z)Ljava/lang/String;")
    c.ldc_str("TrUe").invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "gc_ok2")
    fail_ret(c, -2)
    c.label("gc_ok2")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1).branch(OP_GOTO, "gc_loop")
    c.label("gc_done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave16GcStress", "(I)I", 6, 3, c)

    return cb.build()


def build_wave16_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 16."""
    cb = ClassBuilder("Wave16BadOps")

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("true").invokevirtual("java/lang/StringBuilder", "append", "(Z)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendBoolWithObjArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("true").invokestatic("java/lang/String", "valueOf", "(Z)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringValueOfBoolWithObjArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("A").invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringValueOfCharWithObjArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(42).invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringEqualsIgnoreCaseWithIntArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/String", "equalsIgnoreCase", "(Ljava/lang/String;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringEqualsIgnoreCaseWithNonStr", "()V", 4, 0, c)

    return cb.build()


def build_wave17_test() -> bytes:
    """Wave 17: StringBuilder.append(CharSequence), String.startsWith(String,I), String.regionMatches(I,String,I,I)."""
    cb = ClassBuilder("Wave17Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    def emit_str_chars(c: CodeBuilder, chars: list[int]) -> None:
        emit_sb_chars(c, chars)
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def check_str_eq(c: CodeBuilder, expected: str, ok_label: str, fail_code: int) -> None:
        c.ldc_str(expected).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFNE, ok_label)
        fail_ret(c, fail_code)
        c.label(ok_label)

    # 1. sbAppendCharSeqTest()I -> returns 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_0)
    # self.append(self) when empty
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "cs_id0")
    fail_ret(c, 1)
    c.label("cs_id0")
    # append String as CharSequence
    c.op(OP_ALOAD_0).ldc_str("ab").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "cs_id1")
    fail_ret(c, 2)
    c.label("cs_id1")
    # self.append(self) aliasing ("ab" -> "abab")
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;")
    c.op(OP_POP)
    # append distinct StringBuilder as CharSequence ("abab" + "XY" -> "ababXY")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("XY").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;")
    # append (CharSequence)null -> "null"
    c.op(OP_ACONST_NULL).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    check_str_eq(c, "ababXYnull", "cs_ok1", 3)
    # self.append(self) forcing multiple buffer growths (2048 B -> 4096 B exact cap boundary)
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).ldc_str("Z").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iconst(0).op(OP_ISTORE_2)
    c.label("cs_dbl")
    c.op(OP_ILOAD_2).ldc_int(12).branch(OP_IF_ICMPGE, "cs_dbl_done")
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "cs_dbl")
    c.label("cs_dbl_done")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4096).branch(OP_IF_ICMPEQ, "cs_cap_ok")
    fail_ret(c, 4)
    c.label("cs_cap_ok")
    c.op(OP_ALOAD_0).ldc_int(4095).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord('Z')).branch(OP_IF_ICMPEQ, "cs_last_ok")
    fail_ret(c, 5)
    c.label("cs_last_ok")
    # multi-byte MUTF-8 self.append(self)
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0)
    emit_str_chars(c, [0x0000, 0x00E9, 0x4E2D])
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    emit_str_chars(c, [0x0000, 0x00E9, 0x4E2D, 0x0000, 0x00E9, 0x4E2D])
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "cs_mb_ok")
    fail_ret(c, 6)
    c.label("cs_mb_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCharSeqTest", "()I", 4, 3, c)

    # 2. stringStartsWithOffsetTest()I -> returns 1
    c = CodeBuilder(cb)
    cases_sw = [
        ("abcdef", "abc", 0, 1),
        ("abcdef", "cde", 2, 1),
        ("abcdef", "def", 3, 1),
        ("abcdef", "def", 4, 0),
        ("abcdef", "abc", -1, 0),
        ("abcdef", "abc", -2147483648, 0),
        ("abcdef", "", 0, 1),
        ("abcdef", "", 6, 1),
        ("abcdef", "", 7, 0),
        ("abcdef", "", -1, 0),
        ("", "", 0, 1),
        ("", "", 1, 0),
        ("", "a", 0, 0),
        ("abc", "abcd", 0, 0),
    ]
    for i, (s, p, off, want) in enumerate(cases_sw):
        c.ldc_str(s).ldc_str(p).ldc_int(off)
        c.invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z")
        c.iconst(want).branch(OP_IF_ICMPEQ, f"sw_ok_{i}")
        fail_ret(c, 1 + i)
        c.label(f"sw_ok_{i}")
    # Multi-byte MUTF-8: \u0000 (2B), \u00e9 (2B), \u4e2d (3B), surrogate pair \uD83D\uDE00 (6B)
    emit_str_chars(c, [0x0000, 0x00E9, 0x4E2D, 0xD83D, 0xDE00])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0)
    emit_str_chars(c, [0x00E9, 0x4E2D])
    c.iconst(1).invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "sw_mb0")
    fail_ret(c, 40)
    c.label("sw_mb0")
    c.op(OP_ALOAD_0)
    emit_str_chars(c, [0xDE00])
    c.iconst(4).invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "sw_mb1")
    fail_ret(c, 41)
    c.label("sw_mb1")
    c.op(OP_ALOAD_0).ldc_str("").iconst(5)
    c.invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "sw_mb2")
    fail_ret(c, 42)
    c.label("sw_mb2")
    c.op(OP_ALOAD_0).ldc_str("").iconst(6)
    c.invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z")
    c.iconst(0).branch(OP_IF_ICMPEQ, "sw_mb3")
    fail_ret(c, 43)
    c.label("sw_mb3")
    c.op(OP_ALOAD_0)
    emit_str_chars(c, [0x00E9])
    c.iconst(2).invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z")
    c.iconst(0).branch(OP_IF_ICMPEQ, "sw_mb4")
    fail_ret(c, 44)
    c.label("sw_mb4")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringStartsWithOffsetTest", "()I", 5, 1, c)

    # 3. stringRegionMatchesTest()I -> returns 1
    c = CodeBuilder(cb)
    cases_rm = [
        ("hello world", 6, "world!", 0, 5, 1),
        ("hello world", 6, "world!", 0, 6, 0),
        ("hello world", 0, "hello", 0, 5, 1),
        ("hello world", 0, "Hello", 0, 5, 0),
        ("abc", 3, "xyz", 0, 0, 1),
        ("abc", 0, "xyz", 3, 0, 1),
        ("abc", 4, "xyz", 0, 0, 0),
        ("abc", 0, "xyz", 4, 0, 0),
        ("abc", -1, "abc", 0, 1, 0),
        ("abc", 0, "abc", -1, 1, 0),
        ("abc", 0, "abc", 0, -1, 0),
        ("abc", 0, "abc", 0, 2147483647, 0),
        ("abc", 2147483647, "abc", 0, 0, 0),
        ("abab", 0, "abab", 2, 2, 1),
        ("abab", 0, "abab", 2, 3, 0),
    ]
    for i, (s, toff, o, ooff, length, want) in enumerate(cases_rm):
        c.ldc_str(s).ldc_int(toff).ldc_str(o).ldc_int(ooff).ldc_int(length)
        c.invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z")
        c.iconst(want).branch(OP_IF_ICMPEQ, f"rm_ok_{i}")
        fail_ret(c, 1 + i)
        c.label(f"rm_ok_{i}")
    # Multi-byte MUTF-8 regionMatches
    emit_str_chars(c, [0x0000, 0x00E9, 0x4E2D, 0xD83D, 0xDE00])
    c.op(OP_ASTORE_0)
    emit_str_chars(c, [ord('x'), 0x00E9, 0x4E2D, ord('y')])
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).iconst(1).op(OP_ALOAD_1).iconst(1).iconst(2)
    c.invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "rm_mb0")
    fail_ret(c, 50)
    c.label("rm_mb0")
    c.op(OP_ALOAD_0).iconst(1).op(OP_ALOAD_1).iconst(1).iconst(3)
    c.invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z")
    c.iconst(0).branch(OP_IF_ICMPEQ, "rm_mb1")
    fail_ret(c, 51)
    c.label("rm_mb1")
    c.op(OP_ALOAD_0).iconst(3).op(OP_ALOAD_0).iconst(3).iconst(2)
    c.invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "rm_mb2")
    fail_ret(c, 52)
    c.label("rm_mb2")
    c.op(OP_ALOAD_0).iconst(5).op(OP_ALOAD_1).iconst(4).iconst(0)
    c.invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "rm_mb3")
    fail_ret(c, 53)
    c.label("rm_mb3")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringRegionMatchesTest", "()I", 6, 2, c)

    # 4. wave17ErrorsCaught()I -> returns 31 (bits 0..4)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    # bit 0 (1): self.append(self) beyond JVM_MAX_STRINGBUILDER_CAP (2049 B * 2 = 4098 B > 4096 B)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_DUP).ldc_int(1024).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_DUP).ldc_int(ord('a')).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ASTORE_1)
    c.label("e0_s")
    c.op(OP_ALOAD_1).op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("e0_e")
    c.branch(OP_GOTO, "e0_d")
    c.label("e0_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(1025).branch(OP_IF_ICMPNE, "e0_d")
    c.op(OP_ILOAD_0).iconst(1).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e0_d")
    c.catch("e0_s", "e0_e", "e0_h", "java/lang/OutOfMemoryError")

    # bit 1 (2): startsWith(null, 0) -> NPE
    c.label("e1_s")
    c.ldc_str("abc").op(OP_ACONST_NULL).iconst(0).invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z").op(OP_POP)
    c.label("e1_e")
    c.branch(OP_GOTO, "e1_d")
    c.label("e1_h")
    c.op(OP_POP)
    c.op(OP_ILOAD_0).iconst(2).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e1_d")
    c.catch("e1_s", "e1_e", "e1_h", "java/lang/NullPointerException")

    # bit 2 (4): startsWith(null, -1) -> NPE
    c.label("e2_s")
    c.ldc_str("abc").op(OP_ACONST_NULL).iconst(-1).invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z").op(OP_POP)
    c.label("e2_e")
    c.branch(OP_GOTO, "e2_d")
    c.label("e2_h")
    c.op(OP_POP)
    c.op(OP_ILOAD_0).iconst(4).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e2_d")
    c.catch("e2_s", "e2_e", "e2_h", "java/lang/NullPointerException")

    # bit 3 (8): regionMatches(0, null, 0, 0) -> NPE
    c.label("e3_s")
    c.ldc_str("abc").iconst(0).op(OP_ACONST_NULL).iconst(0).iconst(0)
    c.invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z").op(OP_POP)
    c.label("e3_e")
    c.branch(OP_GOTO, "e3_d")
    c.label("e3_h")
    c.op(OP_POP)
    c.op(OP_ILOAD_0).iconst(8).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e3_d")
    c.catch("e3_s", "e3_e", "e3_h", "java/lang/NullPointerException")

    # bit 4 (16): regionMatches(-1, null, 0, 0) -> NPE
    c.label("e4_s")
    c.ldc_str("abc").iconst(-1).op(OP_ACONST_NULL).iconst(0).iconst(0)
    c.invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z").op(OP_POP)
    c.label("e4_e")
    c.branch(OP_GOTO, "e4_d")
    c.label("e4_h")
    c.op(OP_POP)
    c.op(OP_ILOAD_0).ldc_int(16).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e4_d")
    c.catch("e4_s", "e4_e", "e4_h", "java/lang/NullPointerException")

    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave17ErrorsCaught", "()I", 6, 2, c)

    # 5. sbAppendDummyCharSeq()V -> expected JVM_ERR_UNSUPPORTED_OP
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.new("DummyCharSeq").op(OP_DUP).invokespecial("DummyCharSeq", "<init>", "()V")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;")
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendDummyCharSeq", "()V", 4, 0, c)

    # 6. wave17GcStress(I)I -> returns n*(n+1)/2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)
    c.iconst(1).op(OP_ISTORE_2)
    c.label("gc_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "gc_done")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).ldc_str("rbt").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;")
    c.op(OP_ACONST_NULL).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_3).op(OP_ALOAD_3).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_3).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.op(OP_DUP).ldc_str("nullrbt").iconst(3).invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z")
    c.branch(OP_IFEQ, "gc_bad")
    c.iconst(7).ldc_str("rbtx").iconst(0).iconst(3)
    c.invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z")
    c.branch(OP_IFEQ, "gc_bad")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "gc_loop")
    c.label("gc_bad")
    c.iconst(-1).op(OP_IRETURN)
    c.label("gc_done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave17GcStress", "(I)I", 6, 4, c)

    return cb.build()


def build_wave17_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 17."""
    cb = ClassBuilder("Wave17BadOps")

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_int(42).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCsWithIntArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(1).u1(OP_NEWARRAY, T_INT)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCsWithNonCsObj", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringStartsWithOffWithNonStr", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_str("a").ldc_str("0")
    c.invokevirtual("java/lang/String", "startsWith", "(Ljava/lang/String;I)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringStartsWithOffWithObjOff", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(0).new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).iconst(1).invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringRegionMatchesWithNonStr", "()V", 7, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(0).ldc_str("a").iconst(0).ldc_str("1")
    c.invokevirtual("java/lang/String", "regionMatches", "(ILjava/lang/String;II)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringRegionMatchesWithObjLen", "()V", 6, 0, c)

    return cb.build()


def build_wave18_test() -> bytes:
    """Wave 18: String.regionMatches(Z,I,String,I,I) & StringBuilder.append(CharSequence,I,I)."""
    cb = ClassBuilder("Wave18Test")

    def fail_ret(c: CodeBuilder, code: int) -> None:
        c.iconst(code).op(OP_IRETURN)

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    def emit_str_chars(c: CodeBuilder, chars: list[int]) -> None:
        emit_sb_chars(c, chars)
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def check_str_eq(c: CodeBuilder, expected: str, ok_label: str, fail_code: int) -> None:
        c.ldc_str(expected).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFNE, ok_label)
        fail_ret(c, fail_code)
        c.label(ok_label)

    # 1. stringRegionMatchesIgnoreCaseTest()I -> returns 1
    c = CodeBuilder(cb)
    cases_rmic = [
        ("Hello World", 1, 6, "WORLD!", 0, 5, 1),
        ("Hello World", 0, 6, "WORLD!", 0, 5, 0),
        ("Hello World", 1, 6, "wOrLd!", 0, 6, 0),
        ("AbCdEf", 1, 1, "bCd", 0, 3, 1),
        ("AbCdEf", 2, 1, "BcD", 0, 3, 1),  # non-zero boolean int treated as true
        ("AbCdEf", 0, 1, "BcD", 0, 3, 0),
        ("abc", 1, 3, "XYZ", 0, 0, 1),
        ("abc", 1, 0, "XYZ", 3, 0, 1),
        ("abc", 1, 4, "XYZ", 0, 0, 0),
        ("abc", 1, 0, "XYZ", 4, 0, 0),
        ("abc", 1, -1, "ABC", 0, 1, 0),
        ("abc", 1, 0, "ABC", -1, 1, 0),
        ("abc", 1, 0, "ABC", 0, -1, 0),
        ("abc", 1, 0, "ABC", 0, 2147483647, 0),
        ("abc", 1, 2, "ABC", 0, 2147483647, 0),
        ("abc", 1, 2147483647, "ABC", 0, 0, 0),
        ("abc", 1, -2147483648, "ABC", 0, 0, 0),
        ("Abab", 1, 0, "aBAb", 2, 2, 1),
        ("Abab", 1, 0, "aBAb", 2, 3, 0),
        ("", 1, 0, "", 0, 0, 1),
        ("", 1, 0, "A", 0, 1, 0),
    ]
    for i, (s, ic, toff, o, ooff, length, want) in enumerate(cases_rmic):
        c.ldc_str(s).ldc_int(ic).ldc_int(toff).ldc_str(o).ldc_int(ooff).ldc_int(length)
        c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z")
        c.iconst(want).branch(OP_IF_ICMPEQ, f"rmic_ok_{i}")
        fail_ret(c, 1 + i)
        c.label(f"rmic_ok_{i}")
    # Multi-byte MUTF-8: \u0000, 'A'/\u0061, \u00E9, \u4E2D, surrogate pair \uD83D\uDE00
    emit_str_chars(c, [0x0000, ord('A'), 0x00E9, 0x4E2D, 0xD83D, 0xDE00])
    c.op(OP_ASTORE_0)
    emit_str_chars(c, [0x0000, ord('a'), 0x00E9, 0x4E2D, ord('x')])
    c.op(OP_ASTORE_1)
    # ignoreCase=true matches \u0000 'A' \u00E9 \u4E2D vs \u0000 'a' \u00E9 \u4E2D
    c.op(OP_ALOAD_0).iconst(1).iconst(0).op(OP_ALOAD_1).iconst(0).iconst(4)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "rmic_mb0")
    fail_ret(c, 50)
    c.label("rmic_mb0")
    # ignoreCase=false fails on 'A' vs 'a'
    c.op(OP_ALOAD_0).iconst(0).iconst(0).op(OP_ALOAD_1).iconst(0).iconst(4)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z")
    c.iconst(0).branch(OP_IF_ICMPEQ, "rmic_mb1")
    fail_ret(c, 51)
    c.label("rmic_mb1")
    # non-ASCII \u00C9 vs \u00E9 is NOT folded under ASCII fold
    emit_str_chars(c, [ord('x'), 0x00C9, ord('z')])
    c.iconst(1).iconst(1).op(OP_ALOAD_1).iconst(2).iconst(1)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z")
    c.iconst(0).branch(OP_IF_ICMPEQ, "rmic_mb2")
    fail_ret(c, 52)
    c.label("rmic_mb2")
    # surrogate pair slice match
    c.op(OP_ALOAD_0).iconst(1).iconst(4).op(OP_ALOAD_0).iconst(4).iconst(2)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "rmic_mb3")
    fail_ret(c, 53)
    c.label("rmic_mb3")
    # length-0 at end of multi-byte string
    c.op(OP_ALOAD_0).iconst(1).iconst(6).op(OP_ALOAD_1).iconst(5).iconst(0)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z")
    c.iconst(1).branch(OP_IF_ICMPEQ, "rmic_mb4")
    fail_ret(c, 54)
    c.label("rmic_mb4")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringRegionMatchesIgnoreCaseTest", "()I", 7, 2, c)

    # 2. sbAppendCharSeqRangeTest()I -> returns 1
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_0)
    # empty self slice (0, 0) returns `this`
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).iconst(0).iconst(0)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "csr_id0")
    fail_ret(c, 1)
    c.label("csr_id0")
    # String slice ("abcdef", 2, 5) -> "cde"
    c.op(OP_ALOAD_0).ldc_str("abcdef").iconst(2).iconst(5)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "csr_id1")
    fail_ret(c, 2)
    c.label("csr_id1")
    # distinct StringBuilder slice ("wxyz", 1, 3) -> "xy"
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("wxyz").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).iconst(1).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    # null slicing: (null, 0, 4) -> "null", (null, 1, 3) -> "ul", (null, 2, 2) -> "", (null, 4, 4) -> ""
    c.op(OP_ACONST_NULL).iconst(0).iconst(4)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.op(OP_ACONST_NULL).iconst(1).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.op(OP_ACONST_NULL).iconst(2).iconst(2)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.op(OP_ACONST_NULL).iconst(4).iconst(4)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    # empty String slice ("", 0, 0)
    c.ldc_str("").iconst(0).iconst(0)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    check_str_eq(c, "cdexynullul", "csr_ok1", 3)
    # self.append(self, start, end) aliasing: "abcd" + slice(1, 3) -> "abcdbc"
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).ldc_str("abcd").iconst(0).iconst(4)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).iconst(1).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    check_str_eq(c, "abcdbc", "csr_ok2", 4)
    # self.append(self, 0, self.length()) forcing buffer reallocations to exact 4096 B cap boundary
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).ldc_str("Z").iconst(0).iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iconst(0).op(OP_ISTORE_2)
    c.label("csr_dbl")
    c.op(OP_ILOAD_2).ldc_int(12).branch(OP_IF_ICMPGE, "csr_dbl_done")
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).iconst(0).op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "csr_dbl")
    c.label("csr_dbl_done")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4096).branch(OP_IF_ICMPEQ, "csr_cap_ok")
    fail_ret(c, 5)
    c.label("csr_cap_ok")
    c.op(OP_ALOAD_0).ldc_int(4095).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord('Z')).branch(OP_IF_ICMPEQ, "csr_last_ok")
    fail_ret(c, 6)
    c.label("csr_last_ok")
    # zero-length append at cap boundary (4096) succeeds
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).ldc_int(4096).ldc_int(4096)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    # multi-byte MUTF-8 slice + self-alias slice
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0)
    emit_str_chars(c, [0x0000, 0x00E9, 0x4E2D, 0xD83D, 0xDE00])
    c.iconst(1).iconst(4)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).iconst(0).iconst(2)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    emit_str_chars(c, [0x00E9, 0x4E2D, 0xD83D, 0x00E9, 0x4E2D])
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "csr_mb_ok")
    fail_ret(c, 7)
    c.label("csr_mb_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCharSeqRangeTest", "()I", 6, 3, c)

    # 3. wave18ErrorsCaught()I -> returns 1023 (bits 0..9)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)

    # bit 0 (1): regionMatches(true, 0, null, 0, 0) -> NPE
    c.label("e0_s")
    c.ldc_str("abc").iconst(1).iconst(0).op(OP_ACONST_NULL).iconst(0).iconst(0)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z").op(OP_POP)
    c.label("e0_e")
    c.branch(OP_GOTO, "e0_d")
    c.label("e0_h")
    c.op(OP_POP)
    c.op(OP_ILOAD_0).iconst(1).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e0_d")
    c.catch("e0_s", "e0_e", "e0_h", "java/lang/NullPointerException")

    # bit 1 (2): regionMatches(false, -1, null, 0, 0) -> NPE
    c.label("e1_s")
    c.ldc_str("abc").iconst(0).iconst(-1).op(OP_ACONST_NULL).iconst(0).iconst(0)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z").op(OP_POP)
    c.label("e1_e")
    c.branch(OP_GOTO, "e1_d")
    c.label("e1_h")
    c.op(OP_POP)
    c.op(OP_ILOAD_0).iconst(2).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e1_d")
    c.catch("e1_s", "e1_e", "e1_h", "java/lang/NullPointerException")

    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_1)

    ioob_cases = [
        (2, 4, None, -1, 1),
        (3, 8, None, 2, 1),
        (4, 16, None, 0, 5),
        (5, 32, "abc", -1, 2),
        (6, 64, "abc", 2, 1),
        (7, 128, "abc", 0, 4),
    ]
    for idx, bit, s, start, end in ioob_cases:
        c.label(f"e{idx}_s")
        c.op(OP_ALOAD_1)
        if s is None:
            c.op(OP_ACONST_NULL)
        else:
            c.ldc_str(s)
        c.ldc_int(start).ldc_int(end)
        c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
        c.label(f"e{idx}_e")
        c.branch(OP_GOTO, f"e{idx}_d")
        c.label(f"e{idx}_h")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"e{idx}_d")
        c.catch(f"e{idx}_s", f"e{idx}_e", f"e{idx}_h", "java/lang/IndexOutOfBoundsException")

    # bit 8 (256): self.append(self, 0, 2047) when count == 2050 (2050 + 2047 = 4097 > 4096) -> OOM
    c.op(OP_ALOAD_1).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_1).ldc_int(1025).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    # Note: 1025 U+0000 chars = 2050 MUTF-8 bytes; append(self, 0, 1024) adds 2048 bytes -> 4098 > 4096!
    c.label("e8_s")
    c.op(OP_ALOAD_1).op(OP_ALOAD_1).iconst(0).ldc_int(1024)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("e8_e")
    c.branch(OP_GOTO, "e8_d")
    c.label("e8_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(1025).branch(OP_IF_ICMPNE, "e8_d")
    c.op(OP_ILOAD_0).ldc_int(256).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e8_d")
    c.catch("e8_s", "e8_e", "e8_h", "java/lang/OutOfMemoryError")

    # bit 9 (512): 4095 ASCII bytes + append("\u20AC\u20AC", 0, 1) (+3 B = 4098 > 4096) -> OOM
    c.op(OP_ALOAD_1).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_1).ldc_str("A").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iconst(0).op(OP_ISTORE_2)
    c.label("e9_dbl")
    c.op(OP_ILOAD_2).ldc_int(11).branch(OP_IF_ICMPGE, "e9_dbl_done")
    c.op(OP_ALOAD_1).op(OP_ALOAD_1).iconst(0).op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "e9_dbl")
    c.label("e9_dbl_done")
    # len is 2048; double to 4096 then delete(0, 1) -> 4095 bytes
    c.op(OP_ALOAD_1).op(OP_ALOAD_1).iconst(0).ldc_int(2048)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_1).iconst(0).iconst(1).invokevirtual("java/lang/StringBuilder", "delete", "(II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("e9_s")
    c.op(OP_ALOAD_1)
    emit_str_chars(c, [0x20AC, 0x20AC])
    c.iconst(0).iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("e9_e")
    c.branch(OP_GOTO, "e9_d")
    c.label("e9_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4095).branch(OP_IF_ICMPNE, "e9_d")
    c.op(OP_ILOAD_0).ldc_int(512).op(OP_IOR).op(OP_ISTORE_0)
    c.label("e9_d")
    c.catch("e9_s", "e9_e", "e9_h", "java/lang/OutOfMemoryError")

    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave18ErrorsCaught", "()I", 7, 3, c)

    # 4. sbAppendDummyCharSeqRange()V -> expected JVM_ERR_UNSUPPORTED_OP
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.new("DummyCharSeq").op(OP_DUP).invokespecial("DummyCharSeq", "<init>", "()V")
    c.iconst(0).iconst(0)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendDummyCharSeqRange", "()V", 6, 0, c)

    # 5. wave18GcStress(I)I -> returns n*(n+1)/2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)
    c.iconst(1).op(OP_ISTORE_2)
    c.label("gc_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "gc_done")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).ldc_str("xRbTy").iconst(1).iconst(4)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.op(OP_ACONST_NULL).iconst(1).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_3).op(OP_ALOAD_3).iconst(0).iconst(5)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_3).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    # result is "RbTulRbTul"
    c.op(OP_DUP).iconst(1).iconst(0).ldc_str("rbtUL").iconst(0).iconst(5)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z")
    c.branch(OP_IFEQ, "gc_bad")
    c.iconst(1).iconst(5).ldc_str("rBtUl").iconst(0).iconst(5)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z")
    c.branch(OP_IFEQ, "gc_bad")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "gc_loop")
    c.label("gc_bad")
    c.iconst(-1).op(OP_IRETURN)
    c.label("gc_done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave18GcStress", "(I)I", 8, 4, c)

    return cb.build()


def build_wave18_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 18."""
    cb = ClassBuilder("Wave18BadOps")

    c = CodeBuilder(cb)
    c.ldc_str("abc").ldc_str("t").iconst(0).ldc_str("a").iconst(0).iconst(1)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "regionMatchesIcWithObjFlag", "()V", 7, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(1).iconst(0)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).iconst(1)
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "regionMatchesIcWithNonStr", "()V", 8, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("abc").iconst(1).iconst(0).ldc_str("a").iconst(0).ldc_str("1")
    c.invokevirtual("java/lang/String", "regionMatches", "(ZILjava/lang/String;II)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "regionMatchesIcWithObjLen", "()V", 7, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_int(42).iconst(0).iconst(0)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCsRangeWithIntCs", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(1).u1(OP_NEWARRAY, T_INT).iconst(0).iconst(0)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCsRangeWithNonCsObj", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abc").ldc_str("0").iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCsRangeWithObjStart", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("abc").iconst(0).ldc_str("1")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCsRangeWithObjEnd", "()V", 5, 0, c)

    return cb.build()


def build_wave19_test() -> bytes:
    """Wave 19: StringBuilder.replace, StringBuilder.insert(CharSequence,I,I), String.contentEquals."""
    cb = ClassBuilder("Wave19Test")

    def sb_new_str(c: CodeBuilder, s: str) -> CodeBuilder:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        c.ldc_str(s)
        c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
        return c

    def emit_sb_chars(c: CodeBuilder, chars: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for ch in chars:
            c.ldc_int(ch)
            c.invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")

    def emit_str_chars(c: CodeBuilder, chars: list[int]) -> None:
        emit_sb_chars(c, chars)
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def sb_eq_str(c: CodeBuilder, expected: str, fail_label: str) -> None:
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
        c.ldc_str(expected).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, fail_label)

    # 1. sbReplaceTest()I -> 1 on pass, 0 on fail
    c = CodeBuilder(cb)
    # Shrinking replace + return `this` identity check
    sb_new_str(c, "abcdef").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).iconst(4).ldc_str("XY")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "r_fail")
    c.op(OP_ALOAD_0)
    sb_eq_str(c, "aXYef", "r_fail")

    # Equal-length replace
    c.op(OP_ALOAD_0).iconst(2).iconst(4).ldc_str("ZZ")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "aXZZf", "r_fail")

    # Growing replace past initial 64-byte SB capacity
    sb_new_str(c, "ab").op(OP_ASTORE_0)
    long70 = "0123456789" * 7
    c.op(OP_ALOAD_0).iconst(1).iconst(1).ldc_str(long70)
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "a" + long70 + "b", "r_fail")

    # Empty range insert-style & empty replacement delete-style
    sb_new_str(c, "abcd")
    c.iconst(2).iconst(2).ldc_str("XY")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "abXYcd", "r_fail")
    sb_new_str(c, "abcd")
    c.iconst(1).iconst(3).ldc_str("")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "ad", "r_fail")

    # end > length() clamped, start == length() clamped, empty sb clamped
    sb_new_str(c, "abcd")
    c.iconst(2).ldc_int(99).ldc_str("Z")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "abZ", "r_fail")
    sb_new_str(c, "ab")
    c.iconst(2).iconst(7).ldc_str("cd")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "abcd", "r_fail")
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).iconst(5).ldc_str("hi")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "hi", "r_fail")

    # Multi-byte MUTF-8 replace (shrink & grow)
    emit_sb_chars(c, [ord('a'), 0x00E9, 0x4E2D, ord('z')])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).iconst(3).ldc_str("X")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "aXz", "r_fail")
    c.op(OP_ALOAD_0).iconst(1).iconst(2)
    emit_str_chars(c, [0x4E2D, 0x00E9])
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    emit_str_chars(c, [ord('a'), 0x4E2D, 0x00E9, ord('z')])
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "r_fail")

    # Exact 4096-byte boundary replace (same byte length succeeds)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_0)
    c.iconst(0).op(OP_ISTORE_1)
    c.label("r_fill")
    c.op(OP_ILOAD_1).ldc_int(64).branch(OP_IF_ICMPGE, "r_filled")
    c.op(OP_ALOAD_0).ldc_str("a" * 64)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(1, 1)
    c.branch(OP_GOTO, "r_fill")
    c.label("r_filled")
    c.op(OP_ALOAD_0).iconst(0).ldc_int(10).ldc_str("0123456789")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_DUP).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4096).branch(OP_IF_ICMPNE, "r_fail")
    c.iconst(0).ldc_int(10)
    c.invokevirtual("java/lang/StringBuilder", "substring", "(II)Ljava/lang/String;")
    c.ldc_str("0123456789").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "r_fail")

    c.iconst(1).op(OP_IRETURN)
    c.label("r_fail")
    c.iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbReplaceTest", "()I", 6, 2, c)

    # 2. sbInsertCharSeqRangeTest()I -> 1 on pass, 0 on fail
    c = CodeBuilder(cb)
    # String slice insert at middle, start, end + return `this` identity check
    sb_new_str(c, "ad").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).ldc_str("xbcy").iconst(1).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "i_fail")
    c.op(OP_ALOAD_0).iconst(0).ldc_str("012").iconst(0).iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.iconst(5).ldc_str("XYZ").iconst(2).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "0abcdZ", "i_fail")

    # Distinct StringBuilder slice + empty slice no-op
    sb_new_str(c, "qWERTy").op(OP_ASTORE_1)
    sb_new_str(c, "[]").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).op(OP_ALOAD_1).iconst(1).iconst(5)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.iconst(2).op(OP_ALOAD_1).iconst(3).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "[WERT]", "i_fail")

    # (CharSequence)null slicing
    sb_new_str(c, "ab").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).op(OP_ACONST_NULL).iconst(1).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.iconst(0).op(OP_ACONST_NULL).iconst(0).iconst(4)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.iconst(4).op(OP_ACONST_NULL).iconst(2).iconst(2)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "nullaulb", "i_fail")

    # Self-aliasing Case A: src_off + add_len < ins_off
    sb_new_str(c, "abcdef").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(5).op(OP_ALOAD_0).iconst(0).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "abcdeabcf", "i_fail")

    # Self-aliasing Case A boundary: src_off + add_len == ins_off
    sb_new_str(c, "abcdef").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(3).op(OP_ALOAD_0).iconst(0).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "abcabcdef", "i_fail")

    # Self-aliasing Case B: src_off > ins_off
    sb_new_str(c, "abcdef").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).op(OP_ALOAD_0).iconst(2).iconst(5)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "acdebcdef", "i_fail")

    # Self-aliasing Case B boundary: src_off == ins_off
    sb_new_str(c, "abcdef").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(2).op(OP_ALOAD_0).iconst(2).iconst(5)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "abcdecdef", "i_fail")

    # Self-aliasing Case C: straddling ins_off
    sb_new_str(c, "abcdef").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(3).op(OP_ALOAD_0).iconst(1).iconst(5)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    sb_eq_str(c, "abcbcdedef", "i_fail")

    # Self-aliasing full-buffer insert crossing initial 64-byte SB capacity
    p20 = "0123456789abcdefghij"
    sb_new_str(c, p20 + p20).op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_int(20).op(OP_ALOAD_0).iconst(0).ldc_int(40)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    sb_eq_str(c, p20 + p20 + p20 + p20, "i_fail")

    # Multi-byte MUTF-8 self-insert straddling boundary
    emit_sb_chars(c, [ord('a'), 0x00E9, ord('b'), 0x4E2D, ord('c')])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(2).op(OP_ALOAD_0).iconst(1).iconst(4)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    emit_str_chars(c, [ord('a'), 0x00E9, 0x00E9, ord('b'), 0x4E2D, ord('b'), 0x4E2D, ord('c')])
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "i_fail")

    c.iconst(1).op(OP_IRETURN)
    c.label("i_fail")
    c.iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertCharSeqRangeTest", "()I", 7, 2, c)

    # 3. stringContentEqualsTest()I -> 1 on pass, 0 on fail
    c = CodeBuilder(cb)
    # String vs String
    c.ldc_str("hello").ldc_str("hello")
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFEQ, "ce_fail")
    c.ldc_str("hello").ldc_str("world")
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFNE, "ce_fail")

    # String vs StringBuilder
    sb_new_str(c, "hello").op(OP_ASTORE_0)
    c.ldc_str("hello").op(OP_ALOAD_0)
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFEQ, "ce_fail")
    c.ldc_str("hell").op(OP_ALOAD_0)
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFNE, "ce_fail")

    # Empty comparisons
    c.ldc_str("").ldc_str("")
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFEQ, "ce_fail")
    c.ldc_str("").new("java/lang/StringBuilder").op(OP_DUP)
    c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFEQ, "ce_fail")
    c.ldc_str("").op(OP_ALOAD_0)
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFNE, "ce_fail")

    # null -> false
    c.ldc_str("hello").op(OP_ACONST_NULL)
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFNE, "ce_fail")

    # Live mutation tracking
    c.op(OP_ALOAD_0).iconst(1).iconst(4).ldc_str("a")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.ldc_str("hao").op(OP_ALOAD_0)
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFEQ, "ce_fail")

    # Multi-byte MUTF-8 including embedded NUL (0xC0 0x80)
    emit_sb_chars(c, [0x00E9, 0x4E2D, 0x0000])
    c.op(OP_ASTORE_0)
    emit_str_chars(c, [0x00E9, 0x4E2D, 0x0000])
    c.op(OP_ALOAD_0)
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFEQ, "ce_fail")

    c.iconst(1).op(OP_IRETURN)
    c.label("ce_fail")
    c.iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringContentEqualsTest", "()I", 5, 1, c)

    # 4. wave19ErrorsCaught()I -> bitmask 4095 (12 checks)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)  # mask
    sb_new_str(c, "abcd").op(OP_ASTORE_1)

    def catch_sioobe_check(tag: str, bit: int, body) -> None:
        c.label(f"{tag}_s")
        body()
        c.label(f"{tag}_e")
        c.branch(OP_GOTO, f"{tag}_d")
        c.label(f"{tag}_h")
        c.op(OP_POP)
        c.op(OP_ALOAD_1)
        sb_eq_str(c, "abcd", f"{tag}_d")
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"{tag}_d")
        c.catch(f"{tag}_s", f"{tag}_e", f"{tag}_h", "java/lang/StringIndexOutOfBoundsException")

    # bit 0: replace(-1, 1, "x") -> SIOOBE
    catch_sioobe_check("w19_0", 1, lambda: (
        c.op(OP_ALOAD_1).iconst(-1).iconst(1).ldc_str("x")
        .invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    # bit 1: replace(5, 6, "x") -> SIOOBE
    catch_sioobe_check("w19_1", 2, lambda: (
        c.op(OP_ALOAD_1).iconst(5).ldc_int(6).ldc_str("x")
        .invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    # bit 2: replace(3, 2, "x") -> SIOOBE
    catch_sioobe_check("w19_2", 4, lambda: (
        c.op(OP_ALOAD_1).iconst(3).iconst(2).ldc_str("x")
        .invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    # bit 3: replace(0, 1, null) -> NPE
    c.label("w19_3_s")
    c.op(OP_ALOAD_1).iconst(0).iconst(1).op(OP_ACONST_NULL)
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("w19_3_e")
    c.branch(OP_GOTO, "w19_3_d")
    c.label("w19_3_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_1)
    sb_eq_str(c, "abcd", "w19_3_d")
    c.op(OP_ILOAD_0).ldc_int(8).op(OP_IOR).op(OP_ISTORE_0)
    c.label("w19_3_d")
    c.catch("w19_3_s", "w19_3_e", "w19_3_h", "java/lang/NullPointerException")

    # bit 4: replace(3, 2, null) -> SIOOBE (bounds checked before NPE)
    catch_sioobe_check("w19_4", 16, lambda: (
        c.op(OP_ALOAD_1).iconst(3).iconst(2).op(OP_ACONST_NULL)
        .invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    ))

    # Build 4096-byte SB in local 2 for OOM replace checks
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_2)
    c.iconst(0).op(OP_ISTORE_3)
    c.label("w19_fill")
    c.op(OP_ILOAD_3).ldc_int(64).branch(OP_IF_ICMPGE, "w19_filled")
    c.op(OP_ALOAD_2).ldc_str("x" * 64)
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(3, 1)
    c.branch(OP_GOTO, "w19_fill")
    c.label("w19_filled")

    # bit 5: replace(0, 0, "X") at 4096 bytes -> OOM, untouched
    c.label("w19_5_s")
    c.op(OP_ALOAD_2).iconst(0).iconst(0).ldc_str("X")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("w19_5_e")
    c.branch(OP_GOTO, "w19_5_d")
    c.label("w19_5_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_2).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4096).branch(OP_IF_ICMPNE, "w19_5_d")
    c.op(OP_ILOAD_0).ldc_int(32).op(OP_IOR).op(OP_ISTORE_0)
    c.label("w19_5_d")
    c.catch("w19_5_s", "w19_5_e", "w19_5_h", "java/lang/OutOfMemoryError")

    # bit 6: replace(0, 1, "XX") at 4096 bytes -> OOM, untouched (first char still 'x')
    c.label("w19_6_s")
    c.op(OP_ALOAD_2).iconst(0).iconst(1).ldc_str("XX")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("w19_6_e")
    c.branch(OP_GOTO, "w19_6_d")
    c.label("w19_6_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_2).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4096).branch(OP_IF_ICMPNE, "w19_6_d")
    c.op(OP_ALOAD_2).iconst(0).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord('x')).branch(OP_IF_ICMPNE, "w19_6_d")
    c.op(OP_ILOAD_0).ldc_int(64).op(OP_IOR).op(OP_ISTORE_0)
    c.label("w19_6_d")
    c.catch("w19_6_s", "w19_6_e", "w19_6_h", "java/lang/OutOfMemoryError")

    def catch_ioobe_check(tag: str, bit: int, body) -> None:
        c.label(f"{tag}_s")
        body()
        c.label(f"{tag}_e")
        c.branch(OP_GOTO, f"{tag}_d")
        c.label(f"{tag}_h")
        c.op(OP_POP)
        c.op(OP_ALOAD_1)
        sb_eq_str(c, "abcd", f"{tag}_d")
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"{tag}_d")
        c.catch(f"{tag}_s", f"{tag}_e", f"{tag}_h", "java/lang/IndexOutOfBoundsException")

    # bit 7: insert(-1, "ab", 0, 1) -> IOOBE
    catch_ioobe_check("w19_7", 128, lambda: (
        c.op(OP_ALOAD_1).iconst(-1).ldc_str("ab").iconst(0).iconst(1)
        .invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    # bit 8: insert(5, "ab", 0, 0) -> IOOBE (dstOff > len even with empty slice)
    catch_ioobe_check("w19_8", 256, lambda: (
        c.op(OP_ALOAD_1).iconst(5).ldc_str("ab").iconst(0).iconst(0)
        .invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    # bit 9: insert(0, "ab", 1, 3) -> IOOBE
    catch_ioobe_check("w19_9", 512, lambda: (
        c.op(OP_ALOAD_1).iconst(0).ldc_str("ab").iconst(1).iconst(3)
        .invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    # bit 10: insert(0, null, 0, 5) -> IOOBE
    catch_ioobe_check("w19_10", 1024, lambda: (
        c.op(OP_ALOAD_1).iconst(0).op(OP_ACONST_NULL).iconst(0).iconst(5)
        .invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    ))

    # bit 11: insert 3-byte char into 4095-byte SB -> OOM, untouched
    c.op(OP_ALOAD_2).ldc_int(4095).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.label("w19_11_s")
    c.op(OP_ALOAD_2).iconst(0)
    emit_str_chars(c, [0x20AC, 0x20AC])
    c.iconst(0).iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    c.label("w19_11_e")
    c.branch(OP_GOTO, "w19_11_d")
    c.label("w19_11_h")
    c.op(OP_POP)
    c.op(OP_ALOAD_2).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4095).branch(OP_IF_ICMPNE, "w19_11_d")
    c.op(OP_ILOAD_0).ldc_int(2048).op(OP_IOR).op(OP_ISTORE_0)
    c.label("w19_11_d")
    c.catch("w19_11_s", "w19_11_e", "w19_11_h", "java/lang/OutOfMemoryError")

    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave19ErrorsCaught", "()I", 7, 4, c)

    # 5. sbInsertDummyCharSeqRange()V -> expected JVM_ERR_UNSUPPORTED_OP
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).new("DummyCharSeq").op(OP_DUP).invokespecial("DummyCharSeq", "<init>", "()V")
    c.iconst(0).iconst(0)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertDummyCharSeqRange", "()V", 7, 0, c)

    # 6. stringContentEqualsDummyCharSeq()V -> expected JVM_ERR_UNSUPPORTED_OP
    c = CodeBuilder(cb)
    c.ldc_str("abc").new("DummyCharSeq").op(OP_DUP).invokespecial("DummyCharSeq", "<init>", "()V")
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringContentEqualsDummyCharSeq", "()V", 4, 0, c)

    # 7. wave19GcStress(I)I -> returns n*(n+1)/2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)
    c.iconst(1).op(OP_ISTORE_2)
    c.label("g19_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "g19_done")
    sb_new_str(c, "abef").op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).iconst(2).op(OP_ACONST_NULL).iconst(1).iconst(3)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")
    c.iconst(2).iconst(4).ldc_str("cd")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;")
    # sb is now "abcdef"
    c.iconst(3).op(OP_ALOAD_3).iconst(1).iconst(5)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP)
    # sb is now "abcbcdedef"
    c.ldc_str("abcbcdedef").op(OP_ALOAD_3)
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z")
    c.branch(OP_IFEQ, "g19_bad")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "g19_loop")
    c.label("g19_bad")
    c.iconst(-1).op(OP_IRETURN)
    c.label("g19_done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave19GcStress", "(I)I", 7, 4, c)

    return cb.build()


def build_wave19_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 19."""
    cb = ClassBuilder("Wave19BadOps")

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("0").iconst(0).ldc_str("x")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbReplaceWithObjStart", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("0").ldc_str("x")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbReplaceWithObjEnd", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).iconst(0)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/StringBuilder", "replace", "(IILjava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbReplaceWithNonStr", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("0").ldc_str("ab").iconst(0).iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertCsRangeWithObjOff", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_int(42).iconst(0).iconst(0)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertCsRangeWithIntCs", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).iconst(1).u1(OP_NEWARRAY, T_INT).iconst(0).iconst(0)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertCsRangeWithNonCsObj", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("ab").ldc_str("0").iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertCsRangeWithObjStart", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.iconst(0).ldc_str("ab").iconst(0).ldc_str("1")
    c.invokevirtual("java/lang/StringBuilder", "insert", "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertCsRangeWithObjEnd", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("ab").ldc_int(42)
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "strContentEqualsWithIntCs", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("ab").iconst(1).u1(OP_NEWARRAY, T_INT)
    c.invokevirtual("java/lang/String", "contentEquals", "(Ljava/lang/CharSequence;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "strContentEqualsWithNonCsObj", "()V", 4, 0, c)

    return cb.build()


def build_wave20_test() -> bytes:
    """Wave 20: StringBuilder.<init>(String), <init>(I), capacity(), ensureCapacity(I)."""
    cb = ClassBuilder("Wave20Test")

    def emit_str_chars(c: CodeBuilder, code_units: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for cu in code_units:
            c.ldc_int(cu).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def emit_build_4096_str(c: CodeBuilder, local_idx: int, label_prefix: str) -> None:
        c.ldc_str("a").u1(OP_ASTORE, local_idx)
        c.iconst(0).u1(OP_ISTORE, local_idx + 1)
        c.label(f"{label_prefix}_dbl")
        c.u1(OP_ILOAD, local_idx + 1).ldc_int(12).branch(OP_IF_ICMPGE, f"{label_prefix}_done")
        c.u1(OP_ALOAD, local_idx).u1(OP_ALOAD, local_idx)
        c.invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;")
        c.u1(OP_ASTORE, local_idx)
        c.iinc(local_idx + 1, 1)
        c.branch(OP_GOTO, f"{label_prefix}_dbl")
        c.label(f"{label_prefix}_done")

    # 1. sbInitStringTest()I -> 1 on success
    c = CodeBuilder(cb)
    # Empty string: lazy 0 capacity, length 0, append grows to 64
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_str("")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").branch(OP_IFNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_0).ldc_str("ok")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I")
    c.ldc_int(64).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("ok").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")

    # Non-empty string + mutation does not alias original String
    c.ldc_str("hello").op(OP_ASTORE_1)
    c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_1)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.iconst(5).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I")
    c.ldc_int(64).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).ldc_str("!")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).iconst(0).ldc_int(ord('H'))
    c.invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("Hello!").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")
    c.op(OP_ALOAD_1).ldc_str("hello")
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")

    # Multibyte MUTF-8 string ("a\u00e9\u20ac": 6 bytes, 3 UTF-16 code units)
    emit_str_chars(c, [ord('a'), 0x00E9, 0x20AC])
    c.op(OP_ASTORE_1)
    c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_1)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.iconst(3).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I")
    c.ldc_int(64).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(1).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(0x00E9).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(2).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(0x20AC).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.op(OP_ALOAD_1).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "fail")

    # Exact max 4096-byte string
    emit_build_4096_str(c, 2, "w20_s4k")
    c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_2)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4096).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I")
    c.ldc_int(4096).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord('a')).branch(OP_IF_ICMPNE, "fail")
    c.op(OP_ALOAD_0).ldc_int(4095).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord('a')).branch(OP_IF_ICMPNE, "fail")

    c.iconst(1).op(OP_IRETURN)
    c.label("fail")
    c.iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitStringTest", "()I", 6, 4, c)

    # 2. sbInitCapTest()I -> 1 on success
    c = CodeBuilder(cb)
    # Default ctor
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokevirtual("java/lang/StringBuilder", "capacity", "()I").branch(OP_IFNE, "c_fail")
    # (0) -> cap 0, len 0
    c.new("java/lang/StringBuilder").op(OP_DUP).iconst(0)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").branch(OP_IFNE, "c_fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFNE, "c_fail")
    # (1) -> cap 64 (>= 1)
    c.new("java/lang/StringBuilder").op(OP_DUP).iconst(1)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V")
    c.invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "c_fail")
    # (16) -> cap 64, append "xyz" keeps cap 64
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(16)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "c_fail")
    c.op(OP_ALOAD_0).ldc_str("xyz")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").iconst(3).branch(OP_IF_ICMPNE, "c_fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "c_fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("xyz").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "c_fail")
    # (64) -> cap 64
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(64)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V")
    c.invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "c_fail")
    # (65) -> cap 128
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(65)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V")
    c.invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(128).branch(OP_IF_ICMPNE, "c_fail")
    # (4096) -> cap 4096
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(4096)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(4096).branch(OP_IF_ICMPNE, "c_fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFNE, "c_fail")

    c.iconst(1).op(OP_IRETURN)
    c.label("c_fail")
    c.iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCapTest", "()I", 5, 1, c)

    # 3. sbCapacityEnsureTest()I -> 1 on success
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_0)
    # Ignore <= 0 on unallocated SB
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).iconst(-5).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).ldc_int(-2147483648).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").branch(OP_IFNE, "e_fail")
    # Grow to init cap 64
    c.op(OP_ALOAD_0).ldc_int(10).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "e_fail")
    # Populate and verify no-op calls never shrink or corrupt
    c.op(OP_ALOAD_0).ldc_str("hello")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).ldc_int(64).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).ldc_int(32).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).ldc_int(-100).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "e_fail")
    # Doubling 64 -> 128 -> 256 -> 4096
    c.op(OP_ALOAD_0).ldc_int(65).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(128).branch(OP_IF_ICMPNE, "e_fail")
    c.op(OP_ALOAD_0).ldc_int(250).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(256).branch(OP_IF_ICMPNE, "e_fail")
    c.op(OP_ALOAD_0).ldc_int(4096).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(4096).branch(OP_IF_ICMPNE, "e_fail")
    # Oversized ensureCapacity caps cleanly at 4096 without throwing
    c.op(OP_ALOAD_0).ldc_int(5000).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(4096).branch(OP_IF_ICMPNE, "e_fail")
    c.op(OP_ALOAD_0).ldc_int(2147483647).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(4096).branch(OP_IF_ICMPNE, "e_fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("hello").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "e_fail")
    # Direct jump from small SB to capped 4096 preserves content
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_str("ab")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_int(99999).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(4096).branch(OP_IF_ICMPNE, "e_fail")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("ab").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "e_fail")

    c.iconst(1).op(OP_IRETURN)
    c.label("e_fail")
    c.iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbCapacityEnsureTest", "()I", 5, 1, c)

    # 4. wave20ErrorsCaught()I -> 255 (bits 0..7)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)

    def catch_exc(tag: str, bit: int, exc_cls: str, body) -> None:
        c.label(f"{tag}_s")
        body()
        c.label(f"{tag}_e")
        c.branch(OP_GOTO, f"{tag}_d")
        c.label(f"{tag}_h")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"{tag}_d")
        c.catch(f"{tag}_s", f"{tag}_e", f"{tag}_h", exc_cls)

    # bit 0: new StringBuilder((String)null) -> NPE
    catch_exc("w20_0", 1, "java/lang/NullPointerException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ACONST_NULL)
        .invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V").op(OP_POP)
    ))
    # bit 1: new StringBuilder(-1) -> NegativeArraySizeException
    catch_exc("w20_1", 2, "java/lang/NegativeArraySizeException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).iconst(-1)
        .invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_POP)
    ))
    # bit 2: new StringBuilder(INT32_MIN) -> NegativeArraySizeException
    catch_exc("w20_2", 4, "java/lang/NegativeArraySizeException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(-2147483648)
        .invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_POP)
    ))
    # bit 3: new StringBuilder(4097) -> OutOfMemoryError
    catch_exc("w20_3", 8, "java/lang/OutOfMemoryError", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(4097)
        .invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_POP)
    ))
    # bit 4: new StringBuilder(INT32_MAX) -> OutOfMemoryError
    catch_exc("w20_4", 16, "java/lang/OutOfMemoryError", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(2147483647)
        .invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_POP)
    ))
    # bit 5: new StringBuilder(4097-byte String) -> OutOfMemoryError
    emit_build_4096_str(c, 1, "w20_e4k")
    c.op(OP_ALOAD_1).ldc_str("z")
    c.invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;").op(OP_ASTORE_1)
    catch_exc("w20_5", 32, "java/lang/OutOfMemoryError", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_1)
        .invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V").op(OP_POP)
    ))
    # bit 6: null.capacity() -> NPE
    catch_exc("w20_6", 64, "java/lang/NullPointerException", lambda: (
        c.op(OP_ACONST_NULL).invokevirtual("java/lang/StringBuilder", "capacity", "()I").op(OP_POP)
    ))
    # bit 7: null.ensureCapacity(10) -> NPE
    catch_exc("w20_7", 128, "java/lang/NullPointerException", lambda: (
        c.op(OP_ACONST_NULL).ldc_int(10).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    ))

    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave20ErrorsCaught", "()I", 5, 3, c)

    # 5. wave20GcStress(I)I -> returns n*(n+1)/2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)
    c.iconst(1).op(OP_ISTORE_2)
    c.label("g20_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "g20_done")
    c.ldc_str("hello-").ldc_str("w20")
    c.invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;").op(OP_ASTORE_3)
    c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_3)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V").op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).ldc_int(300).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_3).invokevirtual("java/lang/StringBuilder", "capacity", "()I")
    c.ldc_int(300).branch(OP_IF_ICMPLT, "g20_bad")
    c.op(OP_ALOAD_3).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("hello-w20").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "g20_bad")
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(200)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).ldc_str("ok")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_3).ldc_int(500).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_3).invokevirtual("java/lang/StringBuilder", "capacity", "()I")
    c.ldc_int(500).branch(OP_IF_ICMPLT, "g20_bad")
    c.op(OP_ALOAD_3).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("ok").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "g20_bad")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "g20_loop")
    c.label("g20_bad")
    c.iconst(-1).op(OP_IRETURN)
    c.label("g20_done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave20GcStress", "(I)I", 5, 4, c)

    return cb.build()


def build_wave20_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 20."""
    cb = ClassBuilder("Wave20BadOps")

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_str("16")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCapWithObj", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("x").ldc_int(16)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCapOnNonSb", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).ldc_int(16)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCapOnNull", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(42)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitStrWithInt", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitStrWithNonStrObj", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").ldc_str("b")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitStrOnNonSb", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).ldc_str("a")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitStrOnNull", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.ldc_str("16").invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbEnsureCapWithObj", "()V", 4, 0, c)

    return cb.build()


def build_wave21_test() -> bytes:
    """Wave 21: StringBuilder.<init>(CharSequence), trimToSize(), String.valueOf([C/[CII), toCharArray()."""
    cb = ClassBuilder("Wave21Test")

    def emit_char_array(c: CodeBuilder, code_units: list[int], local_idx: int) -> None:
        c.ldc_int(len(code_units)).u1(OP_NEWARRAY, T_CHAR).u1(OP_ASTORE, local_idx)
        for i, cu in enumerate(code_units):
            c.u1(OP_ALOAD, local_idx).ldc_int(i).ldc_int(cu).op(OP_CASTORE)

    def emit_str_chars(c: CodeBuilder, code_units: list[int]) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for cu in code_units:
            c.ldc_int(cu).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def emit_build_4096_str(c: CodeBuilder, local_idx: int, label_prefix: str) -> None:
        c.ldc_str("a").u1(OP_ASTORE, local_idx)
        c.iconst(0).u1(OP_ISTORE, local_idx + 1)
        c.label(f"{label_prefix}_dbl")
        c.u1(OP_ILOAD, local_idx + 1).ldc_int(12).branch(OP_IF_ICMPGE, f"{label_prefix}_done")
        c.u1(OP_ALOAD, local_idx).u1(OP_ALOAD, local_idx)
        c.invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;")
        c.u1(OP_ASTORE, local_idx)
        c.iinc(local_idx + 1, 1)
        c.branch(OP_GOTO, f"{label_prefix}_dbl")
        c.label(f"{label_prefix}_done")

    # 1. sbInitCharSeqTest()I -> 1 on success
    c = CodeBuilder(cb)
    # Empty String as CharSequence
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_str("")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFNE, "f21_1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").branch(OP_IFNE, "f21_1")
    c.op(OP_ALOAD_0).ldc_str("ok")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("ok").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_1")

    # Non-empty String as CharSequence
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_str("hello")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").iconst(5).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("hello").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_1")

    # Empty StringBuilder as CharSequence
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(256)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_1)
    c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_1)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFNE, "f21_1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").branch(OP_IFNE, "f21_1")

    # Non-empty StringBuilder as CharSequence: independent copy, does not inherit 256 cap
    c.op(OP_ALOAD_1).ldc_str("rbt-os")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_1)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").iconst(6).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "f21_1")
    # Mutate both independently
    c.op(OP_ALOAD_1).iconst(0).ldc_int(ord('R')).invokevirtual("java/lang/StringBuilder", "setCharAt", "(IC)V")
    c.op(OP_ALOAD_0).ldc_str("!").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("rbt-os!").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_1")
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("Rbt-os").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_1")

    # Multibyte MUTF-8 incl. \u0000 as CharSequence
    emit_str_chars(c, [ord('a'), 0x0000, 0x00E9, 0x20AC])
    c.op(OP_ASTORE_1)
    c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_1)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").iconst(4).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").ldc_int(ord('a')).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_0).iconst(1).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").ldc_int(0x0000).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_0).iconst(2).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").ldc_int(0x00E9).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_0).iconst(3).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").ldc_int(0x20AC).branch(OP_IF_ICMPNE, "f21_1")

    # Max 4096-byte String and StringBuilder as CharSequence
    emit_build_4096_str(c, 2, "w21_s4k")
    c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_2)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").ldc_int(4096).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(4096).branch(OP_IF_ICMPNE, "f21_1")
    c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_0)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "length", "()I").ldc_int(4096).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(4096).branch(OP_IF_ICMPNE, "f21_1")
    c.op(OP_ALOAD_1).ldc_int(4095).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").ldc_int(ord('a')).branch(OP_IF_ICMPNE, "f21_1")

    c.iconst(1).op(OP_IRETURN)
    c.label("f21_1")
    c.iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCharSeqTest", "()I", 6, 4, c)

    # 2. sbTrimToSizeTest()I -> 1 on success
    c = CodeBuilder(cb)
    # Unallocated SB: no-op
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").branch(OP_IFNE, "f21_2")
    # Pre-allocated empty SB: shrinks to 0, append works afterward
    c.op(OP_ALOAD_0).ldc_int(512).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(512).branch(OP_IF_ICMPNE, "f21_2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").branch(OP_IFNE, "f21_2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").branch(OP_IFNE, "f21_2")
    c.op(OP_ALOAD_0).ldc_str("hi").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(64).branch(OP_IF_ICMPNE, "f21_2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("hi").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_2")

    # 5-byte payload with 512 cap -> trims to 8 (aligned up from 5), idempotent, append grows cleanly
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(512)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_str("hello").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(8).branch(OP_IF_ICMPNE, "f21_2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(8).branch(OP_IF_ICMPNE, "f21_2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("hello").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_2")
    # Fits in trimmed 8-byte cap
    c.op(OP_ALOAD_0).ldc_str("!").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(8).branch(OP_IF_ICMPNE, "f21_2")
    # Overflowing trimmed cap grows cleanly
    c.op(OP_ALOAD_0).ldc_str("123456").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(16).branch(OP_IF_ICMPNE, "f21_2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("hello!123456").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_2")

    # Exact 16-byte aligned payload trimmed from 4096 -> 16
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(4096)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_str("0123456789abcdef").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(16).branch(OP_IF_ICMPNE, "f21_2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("0123456789abcdef").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_2")

    # Multibyte MUTF-8 ("a\u0000\u00e9\u20ac" = 1+2+2+3 = 8 bytes, 4 UTF-16 chars)
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(512)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_0)
    for cu in [ord('a'), 0x0000, 0x00E9, 0x20AC]:
        c.op(OP_ALOAD_0).ldc_int(cu).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(8).branch(OP_IF_ICMPNE, "f21_2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I").iconst(4).branch(OP_IF_ICMPNE, "f21_2")
    c.op(OP_ALOAD_0).iconst(1).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").branch(OP_IFNE, "f21_2")
    c.op(OP_ALOAD_0).iconst(2).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").ldc_int(0x00E9).branch(OP_IF_ICMPNE, "f21_2")
    c.op(OP_ALOAD_0).iconst(3).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C").ldc_int(0x20AC).branch(OP_IF_ICMPNE, "f21_2")

    # Clear with setLength(0) then trimToSize -> capacity 0
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "setLength", "(I)V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").branch(OP_IFNE, "f21_2")

    c.iconst(1).op(OP_IRETURN)
    c.label("f21_2")
    c.iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbTrimToSizeTest", "()I", 5, 1, c)

    # 3. stringCharArrayTest()I -> 1 on success
    c = CodeBuilder(cb)
    # Empty char[] -> ""
    c.iconst(0).u1(OP_NEWARRAY, T_CHAR).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "isEmpty", "()Z").branch(OP_IFEQ, "f21_3")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "toCharArray", "()[C").op(OP_ARRAYLENGTH).branch(OP_IFNE, "f21_3")

    # ASCII char[] + mutation independence
    emit_char_array(c, [ord('a'), ord('b'), ord('c')], 1)
    c.op(OP_ALOAD_1).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;").op(OP_ASTORE_0)
    c.op(OP_ALOAD_1).iconst(0).ldc_int(ord('Z')).op(OP_CASTORE)
    c.op(OP_ALOAD_0).ldc_str("abc").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_3")

    # Full MUTF-8 round-trip incl. \u0000, 2-byte, 3-byte, surrogate, \uFFFF
    units = [ord('x'), 0x0000, 0x007F, 0x0080, 0x00E9, 0x07FF, 0x0800, 0x20AC, 0xD83D, 0xFFFF]
    emit_char_array(c, units, 1)
    c.op(OP_ALOAD_1).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "length", "()I").ldc_int(len(units)).branch(OP_IF_ICMPNE, "f21_3")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "toCharArray", "()[C").op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).op(OP_ARRAYLENGTH).ldc_int(len(units)).branch(OP_IF_ICMPNE, "f21_3")
    for i, cu in enumerate(units):
        c.op(OP_ALOAD_2).ldc_int(i).op(OP_CALOAD).ldc_int(cu).branch(OP_IF_ICMPNE, "f21_3")
        c.op(OP_ALOAD_0).ldc_int(i).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(cu).branch(OP_IF_ICMPNE, "f21_3")

    # Mutating returned toCharArray() does not affect String
    c.op(OP_ALOAD_2).iconst(0).ldc_int(ord('Q')).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(ord('x')).branch(OP_IF_ICMPNE, "f21_3")

    # valueOf([CII) slices and empty boundary slices
    c.op(OP_ALOAD_1).iconst(1).iconst(4)
    c.invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "length", "()I").iconst(4).branch(OP_IF_ICMPNE, "f21_3")
    for i, cu in enumerate(units[1:5]):
        c.op(OP_ALOAD_0).ldc_int(i).invokevirtual("java/lang/String", "charAt", "(I)C").ldc_int(cu).branch(OP_IF_ICMPNE, "f21_3")
    # valueOf(arr, 0, 0) -> ""
    c.op(OP_ALOAD_1).iconst(0).iconst(0)
    c.invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "isEmpty", "()Z").branch(OP_IFEQ, "f21_3")
    # valueOf(arr, len, 0) -> ""
    c.op(OP_ALOAD_1).ldc_int(len(units)).iconst(0)
    c.invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "isEmpty", "()Z").branch(OP_IFEQ, "f21_3")
    # valueOf(arr, 0, len) round-trip equals String.valueOf(arr)
    c.op(OP_ALOAD_1).iconst(0).ldc_int(len(units))
    c.invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;")
    c.op(OP_ALOAD_1).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_3")

    # Round-trip from String literal -> toCharArray -> valueOf -> equals
    c.ldc_str("rbt-jvm-w21").invokevirtual("java/lang/String", "toCharArray", "()[C")
    c.invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;")
    c.ldc_str("rbt-jvm-w21").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f21_3")

    c.iconst(1).op(OP_IRETURN)
    c.label("f21_3")
    c.iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringCharArrayTest", "()I", 6, 3, c)

    # 4. wave21ErrorsCaught()I -> 2047 (bits 0..10)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    emit_char_array(c, [ord('a'), ord('b'), ord('c')], 2)

    def catch_exc(tag: str, bit: int, exc_cls: str, body) -> None:
        c.label(f"{tag}_s")
        body()
        c.label(f"{tag}_e")
        c.branch(OP_GOTO, f"{tag}_d")
        c.label(f"{tag}_h")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"{tag}_d")
        c.catch(f"{tag}_s", f"{tag}_e", f"{tag}_h", exc_cls)

    # bit 0: new StringBuilder((CharSequence)null) -> NPE
    catch_exc("w21_0", 1, "java/lang/NullPointerException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ACONST_NULL)
        .invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_POP)
    ))
    # bit 1: new StringBuilder((CharSequence)4097-byte String) -> OutOfMemoryError
    emit_build_4096_str(c, 3, "w21_e4k")
    c.op(OP_ALOAD_3).ldc_str("z")
    c.invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;").op(OP_ASTORE_3)
    catch_exc("w21_1", 2, "java/lang/OutOfMemoryError", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).op(OP_ALOAD_3)
        .invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_POP)
    ))
    # bit 2: ((StringBuilder)null).trimToSize() -> NPE
    catch_exc("w21_2", 4, "java/lang/NullPointerException", lambda: (
        c.op(OP_ACONST_NULL).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    ))
    # bit 3: String.valueOf((char[])null) -> NPE
    catch_exc("w21_3", 8, "java/lang/NullPointerException", lambda: (
        c.op(OP_ACONST_NULL).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;").op(OP_POP)
    ))
    # bit 4: String.valueOf((char[])null, 0, 0) -> NPE
    catch_exc("w21_4", 16, "java/lang/NullPointerException", lambda: (
        c.op(OP_ACONST_NULL).iconst(0).iconst(0)
        .invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").op(OP_POP)
    ))
    # bit 5: String.valueOf(chars, -1, 1) -> SIOOBE
    catch_exc("w21_5", 32, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.op(OP_ALOAD_2).iconst(-1).iconst(1)
        .invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").op(OP_POP)
    ))
    # bit 6: String.valueOf(chars, 0, -1) -> SIOOBE
    catch_exc("w21_6", 64, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.op(OP_ALOAD_2).iconst(0).iconst(-1)
        .invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").op(OP_POP)
    ))
    # bit 7: String.valueOf(chars, 4, 0) -> SIOOBE
    catch_exc("w21_7", 128, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.op(OP_ALOAD_2).iconst(4).iconst(0)
        .invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").op(OP_POP)
    ))
    # bit 8: String.valueOf(chars, 2, 2) -> SIOOBE
    catch_exc("w21_8", 256, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.op(OP_ALOAD_2).iconst(2).iconst(2)
        .invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").op(OP_POP)
    ))
    # bit 9: String.valueOf(chars, 1, INT32_MAX) -> SIOOBE (overflow check)
    catch_exc("w21_9", 512, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.op(OP_ALOAD_2).iconst(1).ldc_int(2147483647)
        .invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").op(OP_POP)
    ))
    # bit 10: ((String)null).toCharArray() -> NPE
    catch_exc("w21_10", 1024, "java/lang/NullPointerException", lambda: (
        c.op(OP_ACONST_NULL).invokevirtual("java/lang/String", "toCharArray", "()[C").op(OP_POP)
    ))

    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave21ErrorsCaught", "()I", 6, 5, c)

    # 5. wave21GcStress(I)I -> returns n*(n+1)/2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)
    c.iconst(1).op(OP_ISTORE_2)
    c.label("g21_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "g21_done")
    # Build char[] with \u0000 and multibyte, convert to String and back
    emit_char_array(c, [ord('w'), 0x0000, 0x00E9, 0x20AC, ord('!')], 3)
    c.op(OP_ALOAD_3).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;").u1(OP_ASTORE, 4)
    c.op(OP_ALOAD_3).iconst(1).iconst(3).invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").u1(OP_ASTORE, 5)
    c.u1(OP_ALOAD, 5).invokevirtual("java/lang/String", "toCharArray", "()[C").u1(OP_ASTORE, 6)
    c.u1(OP_ALOAD, 6).op(OP_ARRAYLENGTH).iconst(3).branch(OP_IF_ICMPNE, "g21_bad")
    c.u1(OP_ALOAD, 6).iconst(0).op(OP_CALOAD).branch(OP_IFNE, "g21_bad")
    c.u1(OP_ALOAD, 6).iconst(2).op(OP_CALOAD).ldc_int(0x20AC).branch(OP_IF_ICMPNE, "g21_bad")
    # Construct StringBuilder(CharSequence), grow, trimToSize, verify contents
    c.new("java/lang/StringBuilder").op(OP_DUP).u1(OP_ALOAD, 4)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").u1(OP_ASTORE, 7)
    c.u1(OP_ALOAD, 7).ldc_int(300).invokevirtual("java/lang/StringBuilder", "ensureCapacity", "(I)V")
    c.u1(OP_ALOAD, 7).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.u1(OP_ALOAD, 7).invokevirtual("java/lang/StringBuilder", "capacity", "()I").ldc_int(16).branch(OP_IF_ICMPNE, "g21_bad")
    c.u1(OP_ALOAD, 7).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.u1(OP_ALOAD, 4).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "g21_bad")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "g21_loop")
    c.label("g21_bad")
    c.iconst(-1).op(OP_IRETURN)
    c.label("g21_done")
    c.op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave21GcStress", "(I)I", 6, 8, c)

    # 6. makeNulString()Ljava/lang/String; -> "a\u0000b" (raw MUTF-8 check in host test)
    c = CodeBuilder(cb)
    emit_char_array(c, [ord('a'), 0x0000, ord('b')], 0)
    c.op(OP_ALOAD_0).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;")
    c.op(OP_ARETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "makeNulString", "()Ljava/lang/String;", 4, 1, c)

    # 7. sbTrimReclaimCheck()I -> ldc before SB(512), appends "hello", trims (tail rollback), returns capacity (8)
    c = CodeBuilder(cb)
    c.ldc_str("hello").op(OP_ASTORE_1)
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(512)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbTrimReclaimCheck", "()I", 4, 2, c)

    # 8. sbTrimMidArenaCheck()I -> SB(512) before ldc, appends "hello", trims (free-list), returns capacity (8)
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(512)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(I)V").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).ldc_str("hello").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "trimToSize", "()V")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "capacity", "()I").op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbTrimMidArenaCheck", "()I", 4, 1, c)

    return cb.build()


def build_wave21_malformed_ops() -> bytes:
    """Malformed operand and unsupported CharSequence checks for Wave 21."""
    cb = ClassBuilder("Wave21BadOps")

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).ldc_int(42)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCsWithInt", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP)
    c.iconst(2).u1(OP_NEWARRAY, T_INT)
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCsWithNonCsObj", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").ldc_str("b")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCsOnNonSb", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.op(OP_ACONST_NULL).ldc_str("a")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCsOnNull", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP)
    c.new("DummyCharSeq").op(OP_DUP).invokespecial("DummyCharSeq", "<init>", "()V")
    c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/CharSequence;)V").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInitCsUnsupported", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(1).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "strValOfCharArrWithInt", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "strValOfCharArrWithByteArr", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_CHAR).ldc_str("0").iconst(1)
    c.invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "strValOfCharArrRangeWithObj", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(0).iconst(1)
    c.invokestatic("java/lang/String", "valueOf", "([CII)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "strValOfCharArrRangeWithByteArr", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/Object").op(OP_DUP).invokespecial("java/lang/Object", "<init>", "()V")
    c.invokevirtual("java/lang/String", "toCharArray", "()[C").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "strToCharArrOnNonStr", "()V", 3, 0, c)

    return cb.build()


def build_wave22_test() -> bytes:
    """Wave 22: java/lang/Character classification, case conversion, and radix digit helpers."""
    cb = ClassBuilder("Wave22Test")

    # 1. charClassTest()I -> 1 on success
    c = CodeBuilder(cb)
    # isDigit
    for ch, exp in [
        (ord("0"), 1), (ord("9"), 1), (ord("/"), 0), (ord(":"), 0),
        (ord("a"), 0), (0, 0), (0x00B2, 0), (0x10030, 1),
    ]:
        c.ldc_int(ch).invokestatic("java/lang/Character", "isDigit", "(C)Z")
        c.branch(OP_IFEQ if exp else OP_IFNE, "f22_1")
    # isLetter
    for ch, exp in [
        (ord("A"), 1), (ord("Z"), 1), (ord("a"), 1), (ord("z"), 1),
        (ord("@"), 0), (ord("["), 0), (ord("`"), 0), (ord("{"), 0),
        (ord("0"), 0), (0x00E9, 0), (0x10041, 1),
    ]:
        c.ldc_int(ch).invokestatic("java/lang/Character", "isLetter", "(C)Z")
        c.branch(OP_IFEQ if exp else OP_IFNE, "f22_1")
    # isLetterOrDigit
    for ch, exp in [
        (ord("0"), 1), (ord("9"), 1), (ord("A"), 1), (ord("Z"), 1),
        (ord("a"), 1), (ord("z"), 1), (ord("_"), 0), (ord(" "), 0),
        (ord("-"), 0), (0x00E9, 0), (0x1007A, 1),
    ]:
        c.ldc_int(ch).invokestatic("java/lang/Character", "isLetterOrDigit", "(C)Z")
        c.branch(OP_IFEQ if exp else OP_IFNE, "f22_1")
    # isUpperCase / isLowerCase
    for ch, exp in [
        (ord("A"), 1), (ord("Z"), 1), (ord("a"), 0), (ord("0"), 0),
        (ord("@"), 0), (ord("["), 0), (0x00C9, 0), (0x1005A, 1),
    ]:
        c.ldc_int(ch).invokestatic("java/lang/Character", "isUpperCase", "(C)Z")
        c.branch(OP_IFEQ if exp else OP_IFNE, "f22_1")
    for ch, exp in [
        (ord("a"), 1), (ord("z"), 1), (ord("A"), 0), (ord("9"), 0),
        (ord("`"), 0), (ord("{"), 0), (0x00E9, 0), (0x10061, 1),
    ]:
        c.ldc_int(ch).invokestatic("java/lang/Character", "isLowerCase", "(C)Z")
        c.branch(OP_IFEQ if exp else OP_IFNE, "f22_1")
    # isWhitespace (Java SE BMP rules: excludes NBSP 0x00A0, 0x2007, 0x202F)
    for ch, exp in [
        (0x0009, 1), (0x000A, 1), (0x000B, 1), (0x000C, 1), (0x000D, 1),
        (0x001C, 1), (0x001D, 1), (0x001E, 1), (0x001F, 1), (0x0020, 1),
        (0x1680, 1), (0x2000, 1), (0x2006, 1), (0x2008, 1), (0x200A, 1),
        (0x2028, 1), (0x2029, 1), (0x205F, 1), (0x3000, 1), (0x10020, 1),
        (0x0000, 0), (0x0008, 0), (0x000E, 0), (0x001B, 0),
        (0x00A0, 0), (0x2007, 0), (0x202F, 0), (ord("A"), 0),
    ]:
        c.ldc_int(ch).invokestatic("java/lang/Character", "isWhitespace", "(C)Z")
        c.branch(OP_IFEQ if exp else OP_IFNE, "f22_1")
    c.iconst(1).op(OP_IRETURN)
    c.label("f22_1").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "charClassTest", "()I", 3, 0, c)

    # 2. charCaseTest()I -> 1 on success
    c = CodeBuilder(cb)
    for ch, exp in [
        (ord("a"), ord("A")), (ord("z"), ord("Z")), (ord("A"), ord("A")),
        (ord("0"), ord("0")), (ord("`"), ord("`")), (ord("{"), ord("{")),
        (0x00E9, 0x00E9), (0, 0), (0x10061, ord("A")),
    ]:
        c.ldc_int(ch).invokestatic("java/lang/Character", "toUpperCase", "(C)C")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f22_2")
    for ch, exp in [
        (ord("A"), ord("a")), (ord("Z"), ord("z")), (ord("a"), ord("a")),
        (ord("9"), ord("9")), (ord("@"), ord("@")), (ord("["), ord("[")),
        (0x00C9, 0x00C9), (0, 0), (0x10041, ord("a")),
    ]:
        c.ldc_int(ch).invokestatic("java/lang/Character", "toLowerCase", "(C)C")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f22_2")
    c.iconst(1).op(OP_IRETURN)
    c.label("f22_2").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "charCaseTest", "()I", 3, 0, c)

    # 3. charDigitTest()I -> 1 on success
    c = CodeBuilder(cb)
    for ch, radix, exp in [
        (ord("0"), 10, 0), (ord("9"), 10, 9), (ord("a"), 10, -1),
        (ord("a"), 16, 10), (ord("F"), 16, 15), (ord("g"), 16, -1),
        (ord("z"), 36, 35), (ord("Z"), 36, 35), (ord("1"), 2, 1),
        (ord("2"), 2, -1), (ord("0"), 1, -1), (ord("0"), 37, -1),
        (ord("0"), 0, -1), (ord("0"), -10, -1), (ord("_"), 36, -1),
        (0, 10, -1), (0xFF10, 10, -1), (0x10046, 16, 15),
    ]:
        c.ldc_int(ch).ldc_int(radix).invokestatic("java/lang/Character", "digit", "(CI)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f22_3")
    for dig, radix, exp in [
        (0, 10, ord("0")), (9, 10, ord("9")), (10, 10, 0), (-1, 10, 0),
        (10, 16, ord("a")), (15, 16, ord("f")), (35, 36, ord("z")),
        (36, 36, 0), (1, 2, ord("1")), (2, 2, 0),
        (0, 1, 0), (0, 37, 0), (0, -2, 0),
    ]:
        c.ldc_int(dig).ldc_int(radix).invokestatic("java/lang/Character", "forDigit", "(II)C")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f22_3")
    c.iconst(1).op(OP_IRETURN)
    c.label("f22_3").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "charDigitTest", "()I", 3, 0, c)

    # 4. charRoundTripTest()I -> verifies ASCII 0..127 invariants & radix 2..36 round-trip
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)  # ch
    c.label("rt_ch_loop")
    c.op(OP_ILOAD_0).ldc_int(128).branch(OP_IF_ICMPGE, "rt_radix_start")
    # isLetterOrDigit(ch) == (isLetter(ch) || isDigit(ch))
    c.op(OP_ILOAD_0).invokestatic("java/lang/Character", "isLetterOrDigit", "(C)Z")
    c.op(OP_ILOAD_0).invokestatic("java/lang/Character", "isLetter", "(C)Z")
    c.op(OP_ILOAD_0).invokestatic("java/lang/Character", "isDigit", "(C)Z")
    c.op(OP_IOR)
    c.branch(OP_IF_ICMPNE, "f22_4")
    # if isUpperCase(ch): toLowerCase(ch) is lower and toUpperCase(toLowerCase(ch)) == ch
    c.op(OP_ILOAD_0).invokestatic("java/lang/Character", "isUpperCase", "(C)Z")
    c.branch(OP_IFEQ, "rt_chk_lower")
    c.op(OP_ILOAD_0).invokestatic("java/lang/Character", "toLowerCase", "(C)C").op(OP_ISTORE_1)
    c.op(OP_ILOAD_1).invokestatic("java/lang/Character", "isLowerCase", "(C)Z").branch(OP_IFEQ, "f22_4")
    c.op(OP_ILOAD_1).invokestatic("java/lang/Character", "toUpperCase", "(C)C")
    c.op(OP_ILOAD_0).branch(OP_IF_ICMPNE, "f22_4")
    c.label("rt_chk_lower")
    # if isLowerCase(ch): toUpperCase(ch) is upper and toLowerCase(toUpperCase(ch)) == ch
    c.op(OP_ILOAD_0).invokestatic("java/lang/Character", "isLowerCase", "(C)Z")
    c.branch(OP_IFEQ, "rt_ch_next")
    c.op(OP_ILOAD_0).invokestatic("java/lang/Character", "toUpperCase", "(C)C").op(OP_ISTORE_1)
    c.op(OP_ILOAD_1).invokestatic("java/lang/Character", "isUpperCase", "(C)Z").branch(OP_IFEQ, "f22_4")
    c.op(OP_ILOAD_1).invokestatic("java/lang/Character", "toLowerCase", "(C)C")
    c.op(OP_ILOAD_0).branch(OP_IF_ICMPNE, "f22_4")
    c.label("rt_ch_next")
    c.iinc(0, 1).branch(OP_GOTO, "rt_ch_loop")

    c.label("rt_radix_start")
    c.iconst(2).op(OP_ISTORE_0)  # radix
    c.label("rt_r_loop")
    c.op(OP_ILOAD_0).ldc_int(36).branch(OP_IF_ICMPGT, "rt_ok")
    c.iconst(0).op(OP_ISTORE_1)  # digit
    c.label("rt_d_loop")
    c.op(OP_ILOAD_1).op(OP_ILOAD_0).branch(OP_IF_ICMPGE, "rt_r_next")
    c.op(OP_ILOAD_1).op(OP_ILOAD_0).invokestatic("java/lang/Character", "forDigit", "(II)C").op(OP_ISTORE_2)
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).invokestatic("java/lang/Character", "digit", "(CI)I")
    c.op(OP_ILOAD_1).branch(OP_IF_ICMPNE, "f22_4")
    # uppercase letter digit matches lowercase
    c.op(OP_ILOAD_2).invokestatic("java/lang/Character", "toUpperCase", "(C)C")
    c.op(OP_ILOAD_0).invokestatic("java/lang/Character", "digit", "(CI)I")
    c.op(OP_ILOAD_1).branch(OP_IF_ICMPNE, "f22_4")
    c.iinc(1, 1).branch(OP_GOTO, "rt_d_loop")
    c.label("rt_r_next")
    c.iinc(0, 1).branch(OP_GOTO, "rt_r_loop")

    c.label("rt_ok").iconst(1).op(OP_IRETURN)
    c.label("f22_4").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "charRoundTripTest", "()I", 4, 3, c)

    return cb.build()


def build_wave22_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 22 java/lang/Character natives."""
    cb = ClassBuilder("Wave22BadOps")

    c = CodeBuilder(cb)
    c.ldc_str("0").invokestatic("java/lang/Character", "isDigit", "(C)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "isDigitWithObj", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(ord("0")).invokestatic("java/lang/Character", "isDigit", "(C)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "isDigitWithLong", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").invokestatic("java/lang/Character", "toUpperCase", "(C)C").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "toUpperWithObj", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(ord("a")).ldc_str("16").invokestatic("java/lang/Character", "digit", "(CI)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "digitWithObjRadix", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").ldc_int(16).invokestatic("java/lang/Character", "digit", "(CI)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "digitWithObjChar", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(10).ldc_int(16).invokestatic("java/lang/Character", "forDigit", "(II)C").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "forDigitWithLong", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(ord("a")).invokestatic("java/lang/Character", "unknownMethod", "(C)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownCharMethod", "()V", 2, 0, c)

    return cb.build()


def build_wave23_test() -> bytes:
    """Wave 23: StringBuilder.append([C), append([CII), insert(I[C), String.getChars(II[CI)V."""
    cb = ClassBuilder("Wave23Test")

    def emit_char_array(c: CodeBuilder, code_units: list[int], local_idx: int) -> None:
        c.ldc_int(len(code_units)).u1(OP_NEWARRAY, T_CHAR).u1(OP_ASTORE, local_idx)
        for i, cu in enumerate(code_units):
            c.u1(OP_ALOAD, local_idx).ldc_int(i).ldc_int(cu).op(OP_CASTORE)

    def emit_new_sb(c: CodeBuilder, local_idx: int) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        c.u1(OP_ASTORE, local_idx)

    def emit_fill_sb(c: CodeBuilder, sb_local: int, n_chars: int, label_prefix: str) -> None:
        emit_new_sb(c, sb_local)
        c.ldc_int(n_chars).u1(OP_NEWARRAY, T_CHAR).op(OP_ASTORE_3)
        c.iconst(0).op(OP_ISTORE_2)
        c.label(f"{label_prefix}_fl")
        c.op(OP_ILOAD_2).ldc_int(n_chars).branch(OP_IF_ICMPGE, f"{label_prefix}_fd")
        c.op(OP_ALOAD_3).op(OP_ILOAD_2).ldc_int(ord("a")).op(OP_CASTORE)
        c.iinc(2, 1).branch(OP_GOTO, f"{label_prefix}_fl")
        c.label(f"{label_prefix}_fd")
        c.u1(OP_ALOAD, sb_local).op(OP_ALOAD_3)
        c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;")
        c.op(OP_POP)

    def check_chars(c: CodeBuilder, sb_local: int, expected: list[int], fail_lbl: str) -> None:
        c.u1(OP_ALOAD, sb_local).invokevirtual("java/lang/StringBuilder", "length", "()I")
        c.ldc_int(len(expected)).branch(OP_IF_ICMPNE, fail_lbl)
        for i, cu in enumerate(expected):
            c.u1(OP_ALOAD, sb_local).ldc_int(i)
            c.invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
            c.ldc_int(cu).branch(OP_IF_ICMPNE, fail_lbl)

    # 1. sbAppendCharsTest()I
    c = CodeBuilder(cb)
    emit_new_sb(c, 0)
    c.op(OP_ALOAD_0).ldc_str("hi")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    emit_char_array(c, [ord("a"), ord("b"), ord("c")], 1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_1")
    # Mutate source char[] -> builder must remain unaffected.
    c.op(OP_ALOAD_1).iconst(0).ldc_int(ord("Z")).op(OP_CASTORE)
    # Empty char[] -> no-op, returns this.
    c.op(OP_ALOAD_0).iconst(0).u1(OP_NEWARRAY, T_CHAR)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_1")
    # null char[] -> appends "null".
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("hiabcnull").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "f23_1")
    # Full MUTF-8 round-trip incl. \u0000, 2-byte \u00E9, 3-byte \u20AC, surrogate pair.
    emit_new_sb(c, 0)
    mutf = [0, 0x00E9, 0x20AC, 0xD83D, 0xDE00, ord("Z")]
    emit_char_array(c, mutf, 1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;").op(OP_POP)
    check_chars(c, 0, mutf, "f23_1")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.op(OP_ALOAD_1).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f23_1")
    # Growth past initial 64-byte cap (40 + 40 = 80 bytes).
    emit_new_sb(c, 0)
    c.ldc_int(40).u1(OP_NEWARRAY, T_CHAR).op(OP_ASTORE_1)
    c.iconst(0).op(OP_ISTORE_2)
    c.label("a23_gl")
    c.op(OP_ILOAD_2).ldc_int(40).branch(OP_IF_ICMPGE, "a23_gd")
    c.op(OP_ALOAD_1).op(OP_ILOAD_2).ldc_int(ord("k")).op(OP_CASTORE)
    c.iinc(2, 1).branch(OP_GOTO, "a23_gl")
    c.label("a23_gd")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(80).branch(OP_IF_ICMPNE, "f23_1")
    c.op(OP_ALOAD_0).ldc_int(79).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord("k")).branch(OP_IF_ICMPNE, "f23_1")
    # Exact cap boundary: 4094 + \u0000 (2 bytes) == 4096 bytes succeeds.
    emit_fill_sb(c, 0, 4094, "a23_cap")
    emit_char_array(c, [0], 1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4095).branch(OP_IF_ICMPNE, "f23_1")
    c.op(OP_ALOAD_0).ldc_int(4094).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.branch(OP_IFNE, "f23_1")
    c.iconst(1).op(OP_IRETURN)
    c.label("f23_1").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCharsTest", "()I", 5, 4, c)

    # 2. sbAppendCharsRangeTest()I
    c = CodeBuilder(cb)
    emit_new_sb(c, 0)
    emit_char_array(c, [ord("x"), ord("h"), ord("e"), ord("l"), ord("l"), ord("o"), ord("y")], 1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).iconst(1).iconst(5)
    c.invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_2")
    # Mutate source char[] -> builder unaffected.
    c.op(OP_ALOAD_1).iconst(2).ldc_int(ord("!")).op(OP_CASTORE)
    # Zero-length slices at 0, mid, and end -> no-op, returns this.
    for off in (0, 3, 7):
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).ldc_int(off).iconst(0)
        c.invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;")
        c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_2")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("hello").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "f23_2")
    # Full MUTF-8 slice.
    emit_new_sb(c, 0)
    full_m = [ord("P"), 0, 0x00E9, 0x20AC, 0xD83D, 0xDE00, ord("Q")]
    emit_char_array(c, full_m, 1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).iconst(1).iconst(5)
    c.invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP)
    check_chars(c, 0, full_m[1:6], "f23_2")
    # Exact cap boundary: 4093 + \u20AC (3 bytes) == 4096 bytes succeeds.
    emit_fill_sb(c, 0, 4093, "r23_cap")
    emit_char_array(c, [ord("A"), 0x20AC, ord("B")], 1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).iconst(1).iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4094).branch(OP_IF_ICMPNE, "f23_2")
    c.op(OP_ALOAD_0).ldc_int(4093).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(0x20AC).branch(OP_IF_ICMPNE, "f23_2")
    c.iconst(1).op(OP_IRETURN)
    c.label("f23_2").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbAppendCharsRangeTest", "()I", 5, 4, c)

    # 3. sbInsertCharsTest()I
    c = CodeBuilder(cb)
    emit_new_sb(c, 0)
    c.op(OP_ALOAD_0).ldc_str("bd")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;").op(OP_POP)
    emit_char_array(c, [ord("a")], 1)
    c.op(OP_ALOAD_0).iconst(0).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_3")
    c.op(OP_ALOAD_1).iconst(0).ldc_int(ord("c")).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(2).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_3")
    c.op(OP_ALOAD_1).iconst(0).ldc_int(ord("e")).op(OP_CASTORE)
    c.op(OP_ALOAD_0).iconst(4).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_3")
    # Empty char[] at 0, 2, 5 -> no-op.
    for off in (0, 2, 5):
        c.op(OP_ALOAD_0).ldc_int(off).iconst(0).u1(OP_NEWARRAY, T_CHAR)
        c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;")
        c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_3")
    # null char[] inserts "null" at offset 2.
    c.op(OP_ALOAD_0).iconst(2).op(OP_ACONST_NULL)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPNE, "f23_3")
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.ldc_str("abnullcde").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "f23_3")
    # MUTF-8 offset awareness: base [0, 0x00E9, 0x20AC, 'z'], insert [0, '!', 0x20AC] at UTF-16 offset 2.
    emit_new_sb(c, 0)
    base_m = [0, 0x00E9, 0x20AC, ord("z")]
    ins_m = [0, ord("!"), 0x20AC]
    emit_char_array(c, base_m, 1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;").op(OP_POP)
    emit_char_array(c, ins_m, 1)
    c.op(OP_ALOAD_0).iconst(2).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP)
    check_chars(c, 0, base_m[:2] + ins_m + base_m[2:], "f23_3")
    # Growth past 64-byte initial cap by inserting at offset 0.
    emit_fill_sb(c, 0, 50, "i23_g")
    emit_char_array(c, [ord("X")] * 20, 1)
    c.op(OP_ALOAD_0).iconst(0).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(70).branch(OP_IF_ICMPNE, "f23_3")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord("X")).branch(OP_IF_ICMPNE, "f23_3")
    c.op(OP_ALOAD_0).ldc_int(20).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(ord("a")).branch(OP_IF_ICMPNE, "f23_3")
    # Exact cap boundary: 4093 + \u20AC (3 bytes) at offset 0 == 4096 bytes succeeds.
    emit_fill_sb(c, 0, 4093, "i23_cap")
    emit_char_array(c, [0x20AC], 1)
    c.op(OP_ALOAD_0).iconst(0).op(OP_ALOAD_1)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4094).branch(OP_IF_ICMPNE, "f23_3")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/StringBuilder", "charAt", "(I)C")
    c.ldc_int(0x20AC).branch(OP_IF_ICMPNE, "f23_3")
    c.iconst(1).op(OP_IRETURN)
    c.label("f23_3").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sbInsertCharsTest", "()I", 5, 4, c)

    # 4. stringGetCharsTest()I
    c = CodeBuilder(cb)
    # ASCII subrange copy with untouched sentinels.
    emit_char_array(c, [ord("#")] * 7, 0)
    c.ldc_str("abcdef").iconst(1).iconst(4).op(OP_ALOAD_0).iconst(2)
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    for idx, ch in enumerate([ord("#"), ord("#"), ord("b"), ord("c"), ord("d"), ord("#"), ord("#")]):
        c.op(OP_ALOAD_0).ldc_int(idx).op(OP_CALOAD).ldc_int(ch).branch(OP_IF_ICMPNE, "f23_4")
    # Empty copies on non-empty and empty string, incl. dstBegin == dst.length and char[0].
    c.ldc_str("abc").iconst(3).iconst(3).op(OP_ALOAD_0).ldc_int(7)
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    c.ldc_str("").iconst(0).iconst(0).iconst(0).u1(OP_NEWARRAY, T_CHAR).iconst(0)
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    # Full MUTF-8 copy into offset 2 with sentinels.
    src_u = [ord("A"), 0, 0x00E9, 0x20AC, 0xD83D, 0xDE00, ord("Z")]
    emit_char_array(c, src_u, 1)
    c.op(OP_ALOAD_1).invokestatic("java/lang/String", "valueOf", "([C)Ljava/lang/String;").op(OP_ASTORE_2)
    emit_char_array(c, [ord("!")] * 8, 0)
    c.op(OP_ALOAD_2).iconst(1).ldc_int(6).op(OP_ALOAD_0).iconst(2)
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    want = [ord("!"), ord("!"), 0, 0x00E9, 0x20AC, 0xD83D, 0xDE00, ord("!")]
    for idx, ch in enumerate(want):
        c.op(OP_ALOAD_0).ldc_int(idx).op(OP_CALOAD).ldc_int(ch).branch(OP_IF_ICMPNE, "f23_4")
    # Single \u0000 and single \u20AC extraction.
    emit_char_array(c, [ord("?")], 0)
    c.op(OP_ALOAD_2).iconst(1).iconst(2).op(OP_ALOAD_0).iconst(0)
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    c.op(OP_ALOAD_0).iconst(0).op(OP_CALOAD).branch(OP_IFNE, "f23_4")
    c.op(OP_ALOAD_2).iconst(3).iconst(4).op(OP_ALOAD_0).iconst(0)
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    c.op(OP_ALOAD_0).iconst(0).op(OP_CALOAD).ldc_int(0x20AC).branch(OP_IF_ICMPNE, "f23_4")
    c.iconst(1).op(OP_IRETURN)
    c.label("f23_4").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringGetCharsTest", "()I", 6, 3, c)

    # 5. wave23ErrorsCaught()I -> bits 0..19 = 1048575
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)

    def catch_exc(tag: str, bit: int, exc_cls: str, body) -> None:
        c.label(f"{tag}_s")
        body()
        c.label(f"{tag}_e")
        c.branch(OP_GOTO, f"{tag}_d")
        c.label(f"{tag}_h")
        c.op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(f"{tag}_d")
        c.catch(f"{tag}_s", f"{tag}_e", f"{tag}_h", exc_cls)

    emit_char_array(c, [ord("a"), ord("b")], 1)  # local 1: char[2]
    emit_fill_sb(c, 4, 4095, "e23_cap")          # local 4: sb with 4095 'a' bytes
    emit_char_array(c, [ord("x"), ord("y")], 5)  # local 5: char[2]
    emit_char_array(c, [ord("z")] * 4, 6)        # local 6: char[4]

    # bits 0..4: append([CII) bounds & null checks
    catch_exc("e23_0", 1 << 0, "java/lang/IndexOutOfBoundsException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        .op(OP_ALOAD_1).iconst(-1).iconst(1)
        .invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    catch_exc("e23_1", 1 << 1, "java/lang/IndexOutOfBoundsException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        .op(OP_ALOAD_1).iconst(0).iconst(-1)
        .invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    catch_exc("e23_2", 1 << 2, "java/lang/IndexOutOfBoundsException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        .op(OP_ALOAD_1).iconst(2).iconst(1)
        .invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    catch_exc("e23_3", 1 << 3, "java/lang/IndexOutOfBoundsException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        .op(OP_ALOAD_1).iconst(1).ldc_int(2147483647)
        .invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    catch_exc("e23_4", 1 << 4, "java/lang/NullPointerException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        .op(OP_ACONST_NULL).iconst(0).iconst(0)
        .invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    # bits 5..6: append([C) and append([CII) OOM at 4095 + 2 = 4097 without mutation
    catch_exc("e23_5", 1 << 5, "java/lang/OutOfMemoryError", lambda: (
        c.u1(OP_ALOAD, 4).u1(OP_ALOAD, 5)
        .invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    catch_exc("e23_6", 1 << 6, "java/lang/OutOfMemoryError", lambda: (
        c.u1(OP_ALOAD, 4).u1(OP_ALOAD, 5).iconst(0).iconst(2)
        .invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    # bits 7..10: insert(I[C) bounds (incl. null offset-first) & OOM without mutation
    catch_exc("e23_7", 1 << 7, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        .iconst(-1).op(OP_ALOAD_1)
        .invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    catch_exc("e23_8", 1 << 8, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        .iconst(1).op(OP_ALOAD_1)
        .invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    catch_exc("e23_9", 1 << 9, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
        .iconst(-1).op(OP_ACONST_NULL)
        .invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    catch_exc("e23_10", 1 << 10, "java/lang/OutOfMemoryError", lambda: (
        c.u1(OP_ALOAD, 4).iconst(0).u1(OP_ALOAD, 5)
        .invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP)
    ))
    # Verify local 4 builder was NOT mutated by any of the OOM failures.
    c.u1(OP_ALOAD, 4).invokevirtual("java/lang/StringBuilder", "length", "()I")
    c.ldc_int(4095).branch(OP_IF_ICMPNE, "e23_bad_mut")
    # bits 11..19: String.getChars(II[CI)V bounds & precedence checks
    catch_exc("e23_11", 1 << 11, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.ldc_str("hello").iconst(-1).iconst(1).u1(OP_ALOAD, 6).iconst(0)
        .invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    ))
    catch_exc("e23_12", 1 << 12, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.ldc_str("hello").iconst(2).iconst(1).u1(OP_ALOAD, 6).iconst(0)
        .invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    ))
    catch_exc("e23_13", 1 << 13, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.ldc_str("hello").iconst(0).ldc_int(6).u1(OP_ALOAD, 6).iconst(0)
        .invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    ))
    catch_exc("e23_14", 1 << 14, "java/lang/NullPointerException", lambda: (
        c.ldc_str("hello").iconst(0).iconst(2).op(OP_ACONST_NULL).iconst(0)
        .invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    ))
    catch_exc("e23_15", 1 << 15, "java/lang/StringIndexOutOfBoundsException", lambda: (
        c.ldc_str("hello").iconst(2).iconst(1).op(OP_ACONST_NULL).iconst(0)
        .invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    ))
    catch_exc("e23_16", 1 << 16, "java/lang/NullPointerException", lambda: (
        c.ldc_str("hello").iconst(0).iconst(2).op(OP_ACONST_NULL).iconst(-1)
        .invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    ))
    catch_exc("e23_17", 1 << 17, "java/lang/ArrayIndexOutOfBoundsException", lambda: (
        c.ldc_str("hello").iconst(0).iconst(2).u1(OP_ALOAD, 6).iconst(-1)
        .invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    ))
    catch_exc("e23_18", 1 << 18, "java/lang/ArrayIndexOutOfBoundsException", lambda: (
        c.ldc_str("hello").iconst(0).iconst(3).u1(OP_ALOAD, 6).iconst(2)
        .invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    ))
    catch_exc("e23_19", 1 << 19, "java/lang/ArrayIndexOutOfBoundsException", lambda: (
        c.ldc_str("hello").iconst(0).iconst(0).u1(OP_ALOAD, 6).iconst(5)
        .invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    ))
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    c.label("e23_bad_mut").iconst(-1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave23ErrorsCaught", "()I", 6, 7, c)

    # 6. wave23GcStress(I)I -> returns n*(n+1)/2
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)
    c.iconst(1).op(OP_ISTORE_2)
    emit_char_array(c, [ord("r"), ord("b"), ord("t"), 0, 0x20AC, ord("!")], 3)
    c.label("g23_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGT, "g23_done")
    emit_new_sb(c, 4)
    c.u1(OP_ALOAD, 4).op(OP_ALOAD_3)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.u1(OP_ALOAD, 4).op(OP_ALOAD_3).iconst(1).iconst(4)
    c.invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP)
    c.u1(OP_ALOAD, 4).iconst(2).op(OP_ALOAD_3)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.u1(OP_ALOAD, 4).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")
    c.u1(OP_ASTORE, 5)
    c.ldc_int(6).u1(OP_NEWARRAY, T_CHAR).u1(OP_ASTORE, 6)
    c.u1(OP_ALOAD, 5).iconst(2).ldc_int(8).u1(OP_ALOAD, 6).iconst(0)
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V")
    c.u1(OP_ALOAD, 6).iconst(3).op(OP_CALOAD).branch(OP_IFNE, "g23_bad")
    c.u1(OP_ALOAD, 6).iconst(4).op(OP_CALOAD).ldc_int(0x20AC).branch(OP_IF_ICMPNE, "g23_bad")
    c.op(OP_ILOAD_1).op(OP_ILOAD_2).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1).branch(OP_GOTO, "g23_loop")
    c.label("g23_done").op(OP_ILOAD_1).op(OP_IRETURN)
    c.label("g23_bad").iconst(-1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave23GcStress", "(I)I", 6, 7, c)

    return cb.build()


def build_wave23_malformed_ops() -> bytes:
    """Malformed operand checks for Wave 23 char-array StringBuilder/String natives."""
    cb = ClassBuilder("Wave23BadOps")

    def sb_new(c: CodeBuilder) -> CodeBuilder:
        return c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")

    c = CodeBuilder(cb)
    sb_new(c).iconst(2).u1(OP_NEWARRAY, T_BYTE)
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "appendCharsWithByteArr", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    sb_new(c).ldc_str("ab")
    c.invokevirtual("java/lang/StringBuilder", "append", "([C)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "appendCharsWithString", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    sb_new(c).iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(0).iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "appendCharsRangeWithByteArr", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    sb_new(c).iconst(2).u1(OP_NEWARRAY, T_CHAR).ldc_str("0").iconst(1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "appendCharsRangeWithObjOff", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    sb_new(c).iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(0).ldc_long(1)
    c.invokevirtual("java/lang/StringBuilder", "append", "([CII)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "appendCharsRangeWithLongLen", "()V", 6, 0, c)

    c = CodeBuilder(cb)
    sb_new(c).iconst(0).iconst(2).u1(OP_NEWARRAY, T_BYTE)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "insertCharsWithByteArr", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    sb_new(c).ldc_str("0").iconst(2).u1(OP_NEWARRAY, T_CHAR)
    c.invokevirtual("java/lang/StringBuilder", "insert", "(I[C)Ljava/lang/StringBuilder;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "insertCharsWithObjOff", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("ab").iconst(0).iconst(2).iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(0)
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "getCharsWithByteArr", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("ab").iconst(0).iconst(2).iconst(2).u1(OP_NEWARRAY, T_CHAR).ldc_str("0")
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "getCharsWithObjDstBegin", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("ab").ldc_long(0).iconst(2).iconst(2).u1(OP_NEWARRAY, T_CHAR).iconst(0)
    c.invokevirtual("java/lang/String", "getChars", "(II[CI)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "getCharsWithLongSrcBegin", "()V", 6, 0, c)

    return cb.build()


def build_wave24_test() -> bytes:
    """Wave 24: java/lang/Math int/long helpers & Integer/Long bit utilities."""
    cb = ClassBuilder("Wave24Test")
    i32_min = -(1 << 31)
    i32_max = (1 << 31) - 1
    i64_min = -(1 << 63)
    i64_max = (1 << 63) - 1

    # 1. mathIntLongTest()I -> 1 on success
    c = CodeBuilder(cb)
    # Math.abs(I)I (including INT_MIN two's-complement wrap)
    for x, exp in [
        (0, 0), (1, 1), (-1, 1), (42, 42), (-42, 42),
        (i32_max, i32_max), (i32_min + 1, i32_max), (i32_min, i32_min),
    ]:
        c.ldc_int(x).invokestatic("java/lang/Math", "abs", "(I)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_1")
    # Math.abs(J)J (including LONG_MIN two's-complement wrap)
    for x, exp in [
        (0, 0), (1, 1), (-1, 1), (42, 42), (-42, 42),
        (i64_max, i64_max), (i64_min + 1, i64_max), (i64_min, i64_min),
    ]:
        c.ldc_long(x).invokestatic("java/lang/Math", "abs", "(J)J")
        c.ldc_long(exp).op(OP_LCMP).branch(OP_IFNE, "f24_1")
    # Math.min/max(II)I
    for a, b, mn, mx in [
        (0, 0, 0, 0), (-5, 3, -5, 3), (3, -5, -5, 3), (-10, -2, -10, -2),
        (i32_min, i32_max, i32_min, i32_max), (i32_max, i32_min, i32_min, i32_max),
        (i32_min, i32_min, i32_min, i32_min),
    ]:
        c.ldc_int(a).ldc_int(b).invokestatic("java/lang/Math", "min", "(II)I")
        c.ldc_int(mn).branch(OP_IF_ICMPNE, "f24_1")
        c.ldc_int(a).ldc_int(b).invokestatic("java/lang/Math", "max", "(II)I")
        c.ldc_int(mx).branch(OP_IF_ICMPNE, "f24_1")
    # Math.min/max(JJ)J
    for a, b, mn, mx in [
        (0, 0, 0, 0), (-5, 3, -5, 3), (3, -5, -5, 3),
        (1 << 32, 1 << 31, 1 << 31, 1 << 32),
        (-(1 << 32), -(1 << 31), -(1 << 32), -(1 << 31)),
        (i64_min, i64_max, i64_min, i64_max), (i64_max, i64_min, i64_min, i64_max),
        (i64_min, i64_min, i64_min, i64_min),
    ]:
        c.ldc_long(a).ldc_long(b).invokestatic("java/lang/Math", "min", "(JJ)J")
        c.ldc_long(mn).op(OP_LCMP).branch(OP_IFNE, "f24_1")
        c.ldc_long(a).ldc_long(b).invokestatic("java/lang/Math", "max", "(JJ)J")
        c.ldc_long(mx).op(OP_LCMP).branch(OP_IFNE, "f24_1")
    c.iconst(1).op(OP_IRETURN)
    c.label("f24_1").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "mathIntLongTest", "()I", 4, 0, c)

    # 2. intBitOpsTest()I -> 1 on success
    c = CodeBuilder(cb)
    # numberOfLeadingZeros(I)I
    for x, exp in [
        (0, 32), (1, 31), (2, 30), (-1, 0), (i32_min, 0), (i32_max, 1),
        (0x00010000, 15), (0x00008000, 16), (0x000000FF, 24),
    ]:
        c.ldc_int(x).invokestatic("java/lang/Integer", "numberOfLeadingZeros", "(I)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_2")
    # numberOfTrailingZeros(I)I
    for x, exp in [
        (0, 32), (1, 0), (2, 1), (-1, 0), (i32_min, 31), (i32_max, 0),
        (0x00010000, 16), (0xFFFFFFF0, 4), (0x00800000, 23),
    ]:
        c.ldc_int(x).invokestatic("java/lang/Integer", "numberOfTrailingZeros", "(I)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_2")
    # bitCount(I)I
    for x, exp in [
        (0, 0), (-1, 32), (i32_min, 1), (i32_max, 31),
        (0x55555555, 16), (0xAAAAAAAA, 16), (0x12345678, 13),
    ]:
        c.ldc_int(x).invokestatic("java/lang/Integer", "bitCount", "(I)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_2")
    # reverseBytes(I)I
    for x, exp in [
        (0, 0), (-1, -1), (0x12345678, 0x78563412),
        (0x000000FF, 0xFF000000), (0x01020304, 0x04030201),
    ]:
        c.ldc_int(x).invokestatic("java/lang/Integer", "reverseBytes", "(I)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_2")
    # Double reverseBytes round-trip
    c.ldc_int(0xDEADBEEF).invokestatic("java/lang/Integer", "reverseBytes", "(I)I")
    c.invokestatic("java/lang/Integer", "reverseBytes", "(I)I")
    c.ldc_int(0xDEADBEEF).branch(OP_IF_ICMPNE, "f24_2")
    # rotateLeft(II)I and rotateRight(II)I (including 0, 32, negative, INT_MIN)
    sample_i = 0x12345678
    for dist in [0, 1, 4, 8, 16, 31, 32, 33, -1, -4, -32, i32_min]:
        s = dist & 31
        exp_l = ((sample_i << s) | ((sample_i & 0xFFFFFFFF) >> (32 - s))) & 0xFFFFFFFF if s else sample_i
        exp_r = (((sample_i & 0xFFFFFFFF) >> s) | (sample_i << (32 - s))) & 0xFFFFFFFF if s else sample_i
        c.ldc_int(sample_i).ldc_int(dist).invokestatic("java/lang/Integer", "rotateLeft", "(II)I")
        c.ldc_int(exp_l).branch(OP_IF_ICMPNE, "f24_2")
        c.ldc_int(sample_i).ldc_int(dist).invokestatic("java/lang/Integer", "rotateRight", "(II)I")
        c.ldc_int(exp_r).branch(OP_IF_ICMPNE, "f24_2")
        # rotl(x, d) == rotr(x, -d) and rotr(rotl(x, d), d) == x
        c.ldc_int(sample_i).ldc_int(dist).invokestatic("java/lang/Integer", "rotateLeft", "(II)I")
        c.ldc_int(dist).invokestatic("java/lang/Integer", "rotateRight", "(II)I")
        c.ldc_int(sample_i).branch(OP_IF_ICMPNE, "f24_2")
    # signum(I)I
    for x, exp in [(0, 0), (1, 1), (-1, -1), (42, 1), (-42, -1), (i32_max, 1), (i32_min, -1)]:
        c.ldc_int(x).invokestatic("java/lang/Integer", "signum", "(I)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_2")
    # compare(II)I (including INT_MIN vs INT_MAX where a-b would overflow)
    for a, b, exp in [
        (i32_min, i32_max, -1), (i32_max, i32_min, 1), (i32_min, i32_min, 0),
        (5, 5, 0), (-1, 0, -1), (0, -1, 1), (-10, -2, -1),
    ]:
        c.ldc_int(a).ldc_int(b).invokestatic("java/lang/Integer", "compare", "(II)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_2")
    # Loop over all 32 single-bit ints: nlz(1<<k) == 31-k, ntz(1<<k) == k, bitCount(1<<k) == 1
    c.iconst(0).op(OP_ISTORE_0)
    c.label("i_bit_loop")
    c.op(OP_ILOAD_0).ldc_int(32).branch(OP_IF_ICMPGE, "i_bit_ok")
    c.iconst(1).op(OP_ILOAD_0).op(OP_ISHL).op(OP_ISTORE_1)
    c.op(OP_ILOAD_1).invokestatic("java/lang/Integer", "numberOfLeadingZeros", "(I)I")
    c.ldc_int(31).op(OP_ILOAD_0).op(OP_ISUB).branch(OP_IF_ICMPNE, "f24_2")
    c.op(OP_ILOAD_1).invokestatic("java/lang/Integer", "numberOfTrailingZeros", "(I)I")
    c.op(OP_ILOAD_0).branch(OP_IF_ICMPNE, "f24_2")
    c.op(OP_ILOAD_1).invokestatic("java/lang/Integer", "bitCount", "(I)I")
    c.iconst(1).branch(OP_IF_ICMPNE, "f24_2")
    c.iinc(0, 1).branch(OP_GOTO, "i_bit_loop")
    c.label("i_bit_ok").iconst(1).op(OP_IRETURN)
    c.label("f24_2").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intBitOpsTest", "()I", 4, 2, c)

    # 3. longBitOpsTest()I -> 1 on success
    c = CodeBuilder(cb)
    # numberOfLeadingZeros(J)I
    for x, exp in [
        (0, 64), (1, 63), (2, 62), (-1, 0), (i64_min, 0), (i64_max, 1),
        (1 << 32, 31), (1 << 31, 32), (0x000000FF00000000, 24),
    ]:
        c.ldc_long(x).invokestatic("java/lang/Long", "numberOfLeadingZeros", "(J)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_3")
    # numberOfTrailingZeros(J)I
    for x, exp in [
        (0, 64), (1, 0), (2, 1), (-1, 0), (i64_min, 63), (i64_max, 0),
        (1 << 32, 32), (1 << 31, 31), (0xFFFFFFFFFFFF0000, 16),
    ]:
        c.ldc_long(x).invokestatic("java/lang/Long", "numberOfTrailingZeros", "(J)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_3")
    # bitCount(J)I
    for x, exp in [
        (0, 0), (-1, 64), (i64_min, 1), (i64_max, 63),
        (0x5555555555555555, 32), (0x0123456789ABCDEF, 32),
    ]:
        c.ldc_long(x).invokestatic("java/lang/Long", "bitCount", "(J)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_3")
    # reverseBytes(J)J
    for x, exp in [
        (0, 0), (-1, -1), (0x0102030405060708, 0x0807060504030201),
        (0x00000000000000FF, 0xFF00000000000000),
    ]:
        c.ldc_long(x).invokestatic("java/lang/Long", "reverseBytes", "(J)J")
        c.ldc_long(exp).op(OP_LCMP).branch(OP_IFNE, "f24_3")
    # Double reverseBytes round-trip
    c.ldc_long(0x0123456789ABCDEF).invokestatic("java/lang/Long", "reverseBytes", "(J)J")
    c.invokestatic("java/lang/Long", "reverseBytes", "(J)J")
    c.ldc_long(0x0123456789ABCDEF).op(OP_LCMP).branch(OP_IFNE, "f24_3")
    # rotateLeft(JI)J and rotateRight(JI)J (including 0, 32, 64, negative, INT_MIN)
    sample_l = 0x0123456789ABCDEF
    mask64 = 0xFFFFFFFFFFFFFFFF
    for dist in [0, 1, 8, 32, 63, 64, 65, -1, -32, -64, i32_min]:
        s = dist & 63
        exp_l = ((sample_l << s) | (sample_l >> (64 - s))) & mask64 if s else sample_l
        exp_r = ((sample_l >> s) | (sample_l << (64 - s))) & mask64 if s else sample_l
        c.ldc_long(sample_l).ldc_int(dist).invokestatic("java/lang/Long", "rotateLeft", "(JI)J")
        c.ldc_long(exp_l).op(OP_LCMP).branch(OP_IFNE, "f24_3")
        c.ldc_long(sample_l).ldc_int(dist).invokestatic("java/lang/Long", "rotateRight", "(JI)J")
        c.ldc_long(exp_r).op(OP_LCMP).branch(OP_IFNE, "f24_3")
        c.ldc_long(sample_l).ldc_int(dist).invokestatic("java/lang/Long", "rotateLeft", "(JI)J")
        c.ldc_int(dist).invokestatic("java/lang/Long", "rotateRight", "(JI)J")
        c.ldc_long(sample_l).op(OP_LCMP).branch(OP_IFNE, "f24_3")
    # signum(J)I
    for x, exp in [
        (0, 0), (1, 1), (-1, -1), (1 << 32, 1), (-(1 << 32), -1),
        (i64_max, 1), (i64_min, -1),
    ]:
        c.ldc_long(x).invokestatic("java/lang/Long", "signum", "(J)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_3")
    # compare(JJ)I (including LONG_MIN vs LONG_MAX and high-32-only diff)
    for a, b, exp in [
        (i64_min, i64_max, -1), (i64_max, i64_min, 1), (i64_min, i64_min, 0),
        (0, 0, 0), (1 << 32, 0, 1), (0, 1 << 32, -1), (-1, 0, -1), (0, -1, 1),
    ]:
        c.ldc_long(a).ldc_long(b).invokestatic("java/lang/Long", "compare", "(JJ)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f24_3")
    # Loop over all 64 single-bit longs: nlz(1L<<k) == 63-k, ntz(1L<<k) == k, bitCount(1L<<k) == 1
    c.iconst(0).op(OP_ISTORE_0)
    c.label("l_bit_loop")
    c.op(OP_ILOAD_0).ldc_int(64).branch(OP_IF_ICMPGE, "l_bit_ok")
    c.op(OP_LCONST_1).op(OP_ILOAD_0).op(OP_LSHL).op(OP_LSTORE_1)
    c.op(OP_LLOAD_1).invokestatic("java/lang/Long", "numberOfLeadingZeros", "(J)I")
    c.ldc_int(63).op(OP_ILOAD_0).op(OP_ISUB).branch(OP_IF_ICMPNE, "f24_3")
    c.op(OP_LLOAD_1).invokestatic("java/lang/Long", "numberOfTrailingZeros", "(J)I")
    c.op(OP_ILOAD_0).branch(OP_IF_ICMPNE, "f24_3")
    c.op(OP_LLOAD_1).invokestatic("java/lang/Long", "bitCount", "(J)I")
    c.iconst(1).branch(OP_IF_ICMPNE, "f24_3")
    c.iinc(0, 1).branch(OP_GOTO, "l_bit_loop")
    c.label("l_bit_ok").iconst(1).op(OP_IRETURN)
    c.label("f24_3").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longBitOpsTest", "()I", 4, 3, c)

    return cb.build()


def build_wave24_malformed_ops() -> bytes:
    """Malformed operand and unknown-method checks for Wave 24 Math/Integer/Long natives."""
    cb = ClassBuilder("Wave24BadOps")

    c = CodeBuilder(cb)
    c.ldc_str("x").invokestatic("java/lang/Math", "abs", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "mathAbsIntWithObj", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(1).invokestatic("java/lang/Math", "abs", "(J)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "mathAbsLongWithInt", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(1).ldc_str("2").invokestatic("java/lang/Math", "min", "(II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "mathMinIntWithObj", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).ldc_int(2).invokestatic("java/lang/Math", "max", "(JJ)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "mathMaxLongWithInt", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Integer", "bitCount", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intBitCountWithLong", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(1).ldc_long(2).invokestatic("java/lang/Integer", "rotateLeft", "(II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intRotlWithLongDist", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(1).invokestatic("java/lang/Long", "numberOfLeadingZeros", "(J)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longNlzWithInt", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).ldc_long(2).invokestatic("java/lang/Long", "rotateRight", "(JI)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longRotrWithLongDist", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).ldc_int(2).invokestatic("java/lang/Long", "compare", "(JJ)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longCompareWithInt", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(1).invokestatic("java/lang/Math", "unknownMethod", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownMathMethod", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(1).invokestatic("java/lang/Integer", "unknownMethod", "(I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownIntegerMethod", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Long", "unknownMethod", "(J)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownLongMethod", "()V", 2, 0, c)

    return cb.build()


def build_wave25_test() -> bytes:
    """Wave 25: JVM_MAX_CLASSES=96, String.replace(CharSequence,CharSequence), Arrays.sort/binarySearch([I)."""
    cb = ClassBuilder("Wave25Test")
    i32_min = -(1 << 31)
    i32_max = (1 << 31) - 1
    rep_desc = "(Ljava/lang/CharSequence;Ljava/lang/CharSequence;)Ljava/lang/String;"

    def mk_sb(c: CodeBuilder, text: str) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.ldc_str(text)
        c.invokespecial("java/lang/StringBuilder", "<init>", "(Ljava/lang/String;)V")

    def mk_nul_str(c: CodeBuilder, parts: list) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for p in parts:
            if isinstance(p, int):
                c.iconst(p).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
            else:
                c.ldc_str(p).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def mk_int_arr(c: CodeBuilder, vals: list[int]) -> None:
        c.ldc_int(len(vals)).u1(OP_NEWARRAY, T_INT)
        for idx, v in enumerate(vals):
            c.op(OP_DUP).ldc_int(idx).ldc_int(v).op(OP_IASTORE)

    def assert_str_eq(c: CodeBuilder, exp: str, fail_lbl: str) -> None:
        c.ldc_str(exp).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, fail_lbl)

    def assert_arr_eq(c: CodeBuilder, arr_slot: int, exp: list[int], fail_lbl: str) -> None:
        c.op(OP_ALOAD_0 + arr_slot) if arr_slot <= 3 else c.u1(OP_ALOAD, arr_slot)
        mk_int_arr(c, exp)
        c.invokestatic("java/util/Arrays", "equals", "([I[I)Z")
        c.branch(OP_IFEQ, fail_lbl)

    # 1. stringReplaceCsTest()I -> 1 on success
    c = CodeBuilder(cb)
    # Normal, multiple, non-overlapping, deletion
    c.ldc_str("hello world").ldc_str("world").ldc_str("rbt")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "hello rbt", "f25_1")

    c.ldc_str("abaaba").ldc_str("ab").ldc_str("XY")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "XYaXYa", "f25_1")

    c.ldc_str("aaa").ldc_str("aa").ldc_str("b")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "ba", "f25_1")

    c.ldc_str("ababa").ldc_str("ba").ldc_str("")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "a", "f25_1")

    # Empty target cases
    c.ldc_str("ab").ldc_str("").ldc_str("-")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "-a-b-", "f25_1")

    c.ldc_str("").ldc_str("").ldc_str("xyz")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "xyz", "f25_1")

    # Identity returns (`this`) when unchanged
    c.ldc_str("ab").op(OP_DUP).ldc_str("").ldc_str("")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    c.branch(OP_IF_ACMPNE, "f25_1")

    c.ldc_str("abc").op(OP_DUP).ldc_str("zz").ldc_str("!")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    c.branch(OP_IF_ACMPNE, "f25_1")

    c.ldc_str("").op(OP_DUP).ldc_str("a").ldc_str("b")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    c.branch(OP_IF_ACMPNE, "f25_1")

    # StringBuilder as target and replacement (including empty StringBuilder)
    c.ldc_str("hello world")
    mk_sb(c, "world")
    mk_sb(c, "jvm")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "hello jvm", "f25_1")

    c.ldc_str("ab")
    mk_sb(c, "")
    mk_sb(c, "-")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "-a-b-", "f25_1")

    c.ldc_str("abc")
    mk_sb(c, "b")
    mk_sb(c, "")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "ac", "f25_1")

    c.ldc_str("keep").op(OP_DUP)
    mk_sb(c, "")
    mk_sb(c, "")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    c.branch(OP_IF_ACMPNE, "f25_1")

    # Self-aliasing (s.replace(s, s) and s.replace(s, "aa"))
    c.ldc_str("ababa").op(OP_DUP).op(OP_DUP)
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "ababa", "f25_1")

    c.ldc_str("aa").op(OP_DUP).ldc_str("bbb")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "bbb", "f25_1")

    # MUTF-8 / \u0000 transitions (2B -> 1B, 1B -> 2B, empty-target around \u0000)
    mk_nul_str(c, [0, "a", 0])
    mk_nul_str(c, [0])
    c.ldc_str("X")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "XaX", "f25_1")

    c.ldc_str("aXb").ldc_str("X")
    mk_nul_str(c, [0])
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    mk_nul_str(c, ["a", 0, "b"])
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "f25_1")

    mk_nul_str(c, [0, "a"])
    c.ldc_str("").ldc_str("!")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    mk_nul_str(c, ["!", 0, "!a!"])
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "f25_1")

    # 2-byte and 3-byte BMP MUTF-8 sequences
    c.ldc_str("caf\u00e9 \u2603 \u00e9").ldc_str("\u00e9").ldc_str("\u2603")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "caf\u2603 \u2603 \u2603", "f25_1")

    c.ldc_str("\u00e9\u2603").ldc_str("").ldc_str("|")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    assert_str_eq(c, "|\u00e9|\u2603|", "f25_1")

    c.iconst(1).op(OP_IRETURN)
    c.label("f25_1").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringReplaceCsTest", "()I", 6, 0, c)

    # 2. arraysSortSearchTest()I -> 1 on success
    c = CodeBuilder(cb)
    # Empty array
    mk_int_arr(c, [])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([I)V")
    c.op(OP_ALOAD_0).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([II)I")
    c.iconst(-1).branch(OP_IF_ICMPNE, "f25_2")
    c.op(OP_ALOAD_0).iconst(0).iconst(0).invokestatic("java/util/Arrays", "sort", "([III)V")
    c.op(OP_ALOAD_0).iconst(0).iconst(0).iconst(5)
    c.invokestatic("java/util/Arrays", "binarySearch", "([IIII)I")
    c.iconst(-1).branch(OP_IF_ICMPNE, "f25_2")

    # Single element
    mk_int_arr(c, [42])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([I)V")
    c.op(OP_ALOAD_0).ldc_int(42).invokestatic("java/util/Arrays", "binarySearch", "([II)I")
    c.iconst(0).branch(OP_IF_ICMPNE, "f25_2")
    c.op(OP_ALOAD_0).ldc_int(41).invokestatic("java/util/Arrays", "binarySearch", "([II)I")
    c.iconst(-1).branch(OP_IF_ICMPNE, "f25_2")
    c.op(OP_ALOAD_0).ldc_int(43).invokestatic("java/util/Arrays", "binarySearch", "([II)I")
    c.iconst(-2).branch(OP_IF_ICMPNE, "f25_2")

    # Mixed negatives, duplicates, INT_MIN, INT_MAX
    mk_int_arr(c, [5, -1, i32_max, i32_min, 0, 5, -1, 42])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([I)V")
    assert_arr_eq(c, 0, [i32_min, -1, -1, 0, 5, 5, 42, i32_max], "f25_2")
    for key, exp in [(i32_min, 0), (0, 3), (42, 6), (i32_max, 7), (-100, -2), (3, -5), (100, -8)]:
        c.op(OP_ALOAD_0).ldc_int(key).invokestatic("java/util/Arrays", "binarySearch", "([II)I")
        c.ldc_int(exp).branch(OP_IF_ICMPNE, "f25_2")
    # Duplicate 5 must match index 4 or 5
    c.op(OP_ALOAD_0).iconst(5).invokestatic("java/util/Arrays", "binarySearch", "([II)I")
    c.op(OP_DUP).iconst(4).branch(OP_IF_ICMPLT, "f25_2")
    c.iconst(5).branch(OP_IF_ICMPGT, "f25_2")

    # Reverse-sorted 16 elements
    mk_int_arr(c, list(range(15, -1, -1)))
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([I)V")
    assert_arr_eq(c, 0, list(range(16)), "f25_2")
    c.op(OP_ALOAD_0).ldc_int(11).invokestatic("java/util/Arrays", "binarySearch", "([II)I")
    c.ldc_int(11).branch(OP_IF_ICMPNE, "f25_2")

    # Range sort & range binarySearch leaving outer elements untouched
    mk_int_arr(c, [99, 88, 30, 10, 40, 20, 77, 66])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(2).ldc_int(6).invokestatic("java/util/Arrays", "sort", "([III)V")
    assert_arr_eq(c, 0, [99, 88, 10, 20, 30, 40, 77, 66], "f25_2")
    c.op(OP_ALOAD_0).iconst(2).ldc_int(6).ldc_int(30)
    c.invokestatic("java/util/Arrays", "binarySearch", "([IIII)I")
    c.iconst(4).branch(OP_IF_ICMPNE, "f25_2")
    c.op(OP_ALOAD_0).iconst(2).ldc_int(6).ldc_int(5)
    c.invokestatic("java/util/Arrays", "binarySearch", "([IIII)I")
    c.iconst(-3).branch(OP_IF_ICMPNE, "f25_2")
    c.op(OP_ALOAD_0).iconst(2).ldc_int(6).ldc_int(50)
    c.invokestatic("java/util/Arrays", "binarySearch", "([IIII)I")
    c.ldc_int(-7).branch(OP_IF_ICMPNE, "f25_2")
    c.op(OP_ALOAD_0).iconst(3).iconst(3).ldc_int(20)
    c.invokestatic("java/util/Arrays", "binarySearch", "([IIII)I")
    c.iconst(-4).branch(OP_IF_ICMPNE, "f25_2")

    c.iconst(1).op(OP_IRETURN)
    c.label("f25_2").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysSortSearchTest", "()I", 6, 1, c)

    # 3. wave25ErrorsCaught()I -> 12-bit mask (4095)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)
    mk_int_arr(c, [1, 2, 3, 4])
    c.op(OP_ASTORE_1)

    def trap(bit: int, ex: str, emit_fn) -> None:
        s = f"t25_{bit}_s"
        e = f"t25_{bit}_e"
        h = f"t25_{bit}_h"
        nxt = f"t25_{bit}_n"
        c.label(s)
        emit_fn()
        c.label(e).branch(OP_GOTO, nxt)
        c.label(h).op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(1 << bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(nxt)
        c.catch(s, e, h, ex)

    trap(0, "java/lang/NullPointerException",
         lambda: c.ldc_str("a").op(OP_ACONST_NULL).ldc_str("b").invokevirtual("java/lang/String", "replace", rep_desc).op(OP_POP))
    trap(1, "java/lang/NullPointerException",
         lambda: c.ldc_str("a").ldc_str("b").op(OP_ACONST_NULL).invokevirtual("java/lang/String", "replace", rep_desc).op(OP_POP))
    trap(2, "java/lang/NullPointerException",
         lambda: c.op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "sort", "([I)V"))
    trap(3, "java/lang/NullPointerException",
         lambda: c.op(OP_ACONST_NULL).iconst(2).iconst(1).invokestatic("java/util/Arrays", "sort", "([III)V"))
    trap(4, "java/lang/IllegalArgumentException",
         lambda: c.op(OP_ALOAD_1).iconst(3).iconst(2).invokestatic("java/util/Arrays", "sort", "([III)V"))
    trap(5, "java/lang/ArrayIndexOutOfBoundsException",
         lambda: c.op(OP_ALOAD_1).iconst(-1).iconst(2).invokestatic("java/util/Arrays", "sort", "([III)V"))
    trap(6, "java/lang/ArrayIndexOutOfBoundsException",
         lambda: c.op(OP_ALOAD_1).iconst(0).iconst(5).invokestatic("java/util/Arrays", "sort", "([III)V"))
    trap(7, "java/lang/NullPointerException",
         lambda: c.op(OP_ACONST_NULL).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([II)I").op(OP_POP))
    trap(8, "java/lang/NullPointerException",
         lambda: c.op(OP_ACONST_NULL).iconst(2).iconst(1).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([IIII)I").op(OP_POP))
    trap(9, "java/lang/IllegalArgumentException",
         lambda: c.op(OP_ALOAD_1).iconst(3).iconst(2).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([IIII)I").op(OP_POP))
    trap(10, "java/lang/ArrayIndexOutOfBoundsException",
         lambda: c.op(OP_ALOAD_1).iconst(-1).iconst(2).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([IIII)I").op(OP_POP))
    trap(11, "java/lang/ArrayIndexOutOfBoundsException",
         lambda: c.op(OP_ALOAD_1).iconst(0).iconst(5).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([IIII)I").op(OP_POP))

    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave25ErrorsCaught", "()I", 6, 2, c)

    # 4. wave25GcStress(I)I -> sum_{i=0..n-1} (replaced.length() + sorted_hit_idx)
    # "axax".replace(sb("x"), sb("yy")) -> "ayyayy" (len 6)
    # sort([3, 1, 2, 0]) -> [0, 1, 2, 3], binarySearch(2) -> 2
    # returns n * 8
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)  # sum
    c.iconst(0).op(OP_ISTORE_2)  # i
    c.label("gc25_loop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_0).branch(OP_IF_ICMPGE, "gc25_done")
    c.ldc_str("axax")
    mk_sb(c, "x")
    mk_sb(c, "yy")
    c.invokevirtual("java/lang/String", "replace", rep_desc)
    c.invokevirtual("java/lang/String", "length", "()I")
    mk_int_arr(c, [3, 1, 2, 0])
    c.op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).invokestatic("java/util/Arrays", "sort", "([I)V")
    c.op(OP_ALOAD_3).iconst(2).invokestatic("java/util/Arrays", "binarySearch", "([II)I")
    c.op(OP_IADD).op(OP_ILOAD_1).op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1).branch(OP_GOTO, "gc25_loop")
    c.label("gc25_done").op(OP_ILOAD_1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave25GcStress", "(I)I", 6, 4, c)

    return cb.build()


def build_wave25_malformed_ops() -> bytes:
    """Malformed operand, unsupported CharSequence, and unknown-method checks for Wave 25."""
    cb = ClassBuilder("Wave25BadOps")
    rep_desc = "(Ljava/lang/CharSequence;Ljava/lang/CharSequence;)Ljava/lang/String;"

    c = CodeBuilder(cb)
    c.ldc_str("a").new("DummyCharSeq").op(OP_DUP).invokespecial("DummyCharSeq", "<init>", "()V")
    c.ldc_str("b").invokevirtual("java/lang/String", "replace", rep_desc).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "replaceUnsupportedTargetCs", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").ldc_str("a").new("DummyCharSeq").op(OP_DUP).invokespecial("DummyCharSeq", "<init>", "()V")
    c.invokevirtual("java/lang/String", "replace", rep_desc).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "replaceUnsupportedReplCs", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").iconst(1).u1(OP_NEWARRAY, T_INT)
    c.ldc_str("b").invokevirtual("java/lang/String", "replace", rep_desc).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "replaceNonCsTarget", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").ldc_str("a").iconst(1).u1(OP_NEWARRAY, T_INT)
    c.invokevirtual("java/lang/String", "replace", rep_desc).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "replaceNonCsRepl", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").ldc_str("a").iconst(1)
    c.invokevirtual("java/lang/String", "replace", rep_desc).op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "replaceIntArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).invokestatic("java/util/Arrays", "sort", "([I)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sortByteArray", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(0).iconst(1)
    c.invokestatic("java/util/Arrays", "sort", "([III)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sortRangeByteArray", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/util/Arrays", "sort", "([I)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sortIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).ldc_str("0").iconst(1)
    c.invokestatic("java/util/Arrays", "sort", "([III)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sortRangeBadIdx", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(0)
    c.invokestatic("java/util/Arrays", "binarySearch", "([II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bsearchByteArray", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).iconst(0).iconst(1).iconst(0)
    c.invokestatic("java/util/Arrays", "binarySearch", "([IIII)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bsearchRangeByteArray", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).ldc_str("0")
    c.invokestatic("java/util/Arrays", "binarySearch", "([II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bsearchBadKey", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).invokestatic("java/util/Arrays", "sort", "([J)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownArraysSortLong", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).ldc_long(0)
    c.invokestatic("java/util/Arrays", "binarySearch", "([JJ)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownArraysBsearchLong", "()V", 4, 0, c)

    return cb.build()


def build_wave26_test() -> bytes:
    """Wave 26: Arrays.sort/binarySearch for [J/[C/[B/[S & String.compareToIgnoreCase."""
    cb = ClassBuilder("Wave26Test")
    i64_min = -(1 << 63)
    i64_max = (1 << 63) - 1

    def mk_long_arr(c: CodeBuilder, vals: list[int]) -> None:
        c.ldc_int(len(vals)).u1(OP_NEWARRAY, T_LONG)
        for idx, v in enumerate(vals):
            c.op(OP_DUP).ldc_int(idx).ldc_long(v).op(OP_LASTORE)

    def mk_char_arr(c: CodeBuilder, vals: list[int]) -> None:
        c.ldc_int(len(vals)).u1(OP_NEWARRAY, T_CHAR)
        for idx, v in enumerate(vals):
            c.op(OP_DUP).ldc_int(idx).ldc_int(v).op(OP_CASTORE)

    def mk_byte_arr(c: CodeBuilder, vals: list[int]) -> None:
        c.ldc_int(len(vals)).u1(OP_NEWARRAY, T_BYTE)
        for idx, v in enumerate(vals):
            c.op(OP_DUP).ldc_int(idx).ldc_int(v).op(OP_BASTORE)

    def mk_short_arr(c: CodeBuilder, vals: list[int]) -> None:
        c.ldc_int(len(vals)).u1(OP_NEWARRAY, T_SHORT)
        for idx, v in enumerate(vals):
            c.op(OP_DUP).ldc_int(idx).ldc_int(v).op(OP_SASTORE)

    def mk_nul_str(c: CodeBuilder, parts: list) -> None:
        c.new("java/lang/StringBuilder").op(OP_DUP)
        c.invokespecial("java/lang/StringBuilder", "<init>", "()V")
        for p in parts:
            if isinstance(p, int):
                c.iconst(p).invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;")
            else:
                c.ldc_str(p).invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
        c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;")

    def assert_arr_eq(c: CodeBuilder, slot: int, mk_fn, exp: list[int], desc: str, fail_lbl: str) -> None:
        c.op(OP_ALOAD_0 + slot) if slot <= 3 else c.u1(OP_ALOAD, slot)
        mk_fn(c, exp)
        c.invokestatic("java/util/Arrays", "equals", desc)
        c.branch(OP_IFEQ, fail_lbl)

    def catch_bit(c: CodeBuilder, exc_cls: str, bit: int, lbl: str, setup_fn) -> None:
        s = lbl + "_s"
        e = lbl + "_e"
        h = lbl + "_h"
        nxt = lbl + "_n"
        c.label(s)
        setup_fn(c)
        c.label(e).branch(OP_GOTO, nxt)
        c.label(h).op(OP_POP)
        c.op(OP_ILOAD_0).ldc_int(1 << bit).op(OP_IOR).op(OP_ISTORE_0)
        c.label(nxt)
        c.catch(s, e, h, exc_cls)

    # 1. arraysSortSearchLongTest()I -> 1
    c = CodeBuilder(cb)
    # Empty & singleton
    mk_long_arr(c, [])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([J)V")
    assert_arr_eq(c, 0, mk_long_arr, [], "([J[J)Z", "f26_j")
    c.op(OP_ALOAD_0).ldc_long(0).invokestatic("java/util/Arrays", "binarySearch", "([JJ)I")
    c.ldc_int(-1).branch(OP_IF_ICMPNE, "f26_j")

    mk_long_arr(c, [42])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([J)V")
    assert_arr_eq(c, 0, mk_long_arr, [42], "([J[J)Z", "f26_j")
    c.op(OP_ALOAD_0).ldc_long(42).invokestatic("java/util/Arrays", "binarySearch", "([JJ)I")
    c.branch(OP_IFNE, "f26_j")

    # Full signed 64-bit sort with MIN/MAX/negatives/duplicates
    j_in = [i64_max, -1, 0, i64_min, 5, -1, 1234567890123, -9876543210987]
    j_exp = [i64_min, -9876543210987, -1, -1, 0, 5, 1234567890123, i64_max]
    mk_long_arr(c, j_in)
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([J)V")
    assert_arr_eq(c, 0, mk_long_arr, j_exp, "([J[J)Z", "f26_j")

    # binarySearch hits & insertion points
    c.op(OP_ALOAD_0).ldc_long(i64_min).invokestatic("java/util/Arrays", "binarySearch", "([JJ)I")
    c.branch(OP_IFNE, "f26_j")
    c.op(OP_ALOAD_0).ldc_long(i64_max).invokestatic("java/util/Arrays", "binarySearch", "([JJ)I")
    c.ldc_int(7).branch(OP_IF_ICMPNE, "f26_j")
    c.op(OP_ALOAD_0).ldc_long(0).invokestatic("java/util/Arrays", "binarySearch", "([JJ)I")
    c.ldc_int(4).branch(OP_IF_ICMPNE, "f26_j")
    c.op(OP_ALOAD_0).ldc_long(-2).invokestatic("java/util/Arrays", "binarySearch", "([JJ)I")
    c.ldc_int(-3).branch(OP_IF_ICMPNE, "f26_j")
    c.op(OP_ALOAD_0).ldc_long(10).invokestatic("java/util/Arrays", "binarySearch", "([JJ)I")
    c.ldc_int(-7).branch(OP_IF_ICMPNE, "f26_j")

    # Range sort & range binarySearch
    mk_long_arr(c, [99, 50, -30, 10, -1, 20, -99])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(3).iconst(3).invokestatic("java/util/Arrays", "sort", "([JII)V")
    assert_arr_eq(c, 0, mk_long_arr, [99, 50, -30, 10, -1, 20, -99], "([J[J)Z", "f26_j")
    c.op(OP_ALOAD_0).iconst(1).iconst(6).invokestatic("java/util/Arrays", "sort", "([JII)V")
    assert_arr_eq(c, 0, mk_long_arr, [99, -30, -1, 10, 20, 50, -99], "([J[J)Z", "f26_j")
    c.op(OP_ALOAD_0).iconst(1).iconst(6).ldc_long(20).invokestatic("java/util/Arrays", "binarySearch", "([JIIJ)I")
    c.ldc_int(4).branch(OP_IF_ICMPNE, "f26_j")
    c.op(OP_ALOAD_0).iconst(1).iconst(6).ldc_long(-99).invokestatic("java/util/Arrays", "binarySearch", "([JIIJ)I")
    c.ldc_int(-2).branch(OP_IF_ICMPNE, "f26_j")
    c.op(OP_ALOAD_0).iconst(1).iconst(6).ldc_long(99).invokestatic("java/util/Arrays", "binarySearch", "([JIIJ)I")
    c.ldc_int(-7).branch(OP_IF_ICMPNE, "f26_j")
    c.op(OP_ALOAD_0).iconst(2).iconst(2).ldc_long(-1).invokestatic("java/util/Arrays", "binarySearch", "([JIIJ)I")
    c.ldc_int(-3).branch(OP_IF_ICMPNE, "f26_j")

    c.iconst(1).op(OP_IRETURN)
    c.label("f26_j").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysSortSearchLongTest", "()I", 8, 1, c)

    # 2. arraysSortSearchCharTest()I -> 1 (verifies unsigned 16-bit ordering!)
    c = CodeBuilder(cb)
    mk_char_arr(c, [])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([C)V")
    assert_arr_eq(c, 0, mk_char_arr, [], "([C[C)Z", "f26_c")
    c.op(OP_ALOAD_0).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([CC)I")
    c.ldc_int(-1).branch(OP_IF_ICMPNE, "f26_c")

    c_in = [0xFFFF, 0x8000, 0x7FFF, 0x0000, ord('z'), ord('A'), 0x0000, 0xFFFF]
    c_exp = [0x0000, 0x0000, ord('A'), ord('z'), 0x7FFF, 0x8000, 0xFFFF, 0xFFFF]
    mk_char_arr(c, c_in)
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([C)V")
    assert_arr_eq(c, 0, mk_char_arr, c_exp, "([C[C)Z", "f26_c")

    c.op(OP_ALOAD_0).ldc_int(0x0000).invokestatic("java/util/Arrays", "binarySearch", "([CC)I")
    c.ldc_int(1).branch(OP_IF_ICMPGT, "f26_c")
    c.op(OP_ALOAD_0).ldc_int(0x7FFF).invokestatic("java/util/Arrays", "binarySearch", "([CC)I")
    c.ldc_int(4).branch(OP_IF_ICMPNE, "f26_c")
    c.op(OP_ALOAD_0).ldc_int(0x8000).invokestatic("java/util/Arrays", "binarySearch", "([CC)I")
    c.ldc_int(5).branch(OP_IF_ICMPNE, "f26_c")
    c.op(OP_ALOAD_0).ldc_int(0xFFFF).invokestatic("java/util/Arrays", "binarySearch", "([CC)I")
    c.ldc_int(6).branch(OP_IF_ICMPLT, "f26_c")
    c.op(OP_ALOAD_0).ldc_int(ord('B')).invokestatic("java/util/Arrays", "binarySearch", "([CC)I")
    c.ldc_int(-4).branch(OP_IF_ICMPNE, "f26_c")
    c.op(OP_ALOAD_0).ldc_int(0x8001).invokestatic("java/util/Arrays", "binarySearch", "([CC)I")
    c.ldc_int(-7).branch(OP_IF_ICMPNE, "f26_c")

    # Range sort & search
    mk_char_arr(c, [0xFFFF, ord('d'), 0x8000, ord('a'), 0x0001])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(2).iconst(2).invokestatic("java/util/Arrays", "sort", "([CII)V")
    assert_arr_eq(c, 0, mk_char_arr, [0xFFFF, ord('d'), 0x8000, ord('a'), 0x0001], "([C[C)Z", "f26_c")
    c.op(OP_ALOAD_0).iconst(1).iconst(4).invokestatic("java/util/Arrays", "sort", "([CII)V")
    assert_arr_eq(c, 0, mk_char_arr, [0xFFFF, ord('a'), ord('d'), 0x8000, 0x0001], "([C[C)Z", "f26_c")
    c.op(OP_ALOAD_0).iconst(1).iconst(4).ldc_int(0x8000).invokestatic("java/util/Arrays", "binarySearch", "([CIIC)I")
    c.ldc_int(3).branch(OP_IF_ICMPNE, "f26_c")
    c.op(OP_ALOAD_0).iconst(1).iconst(4).ldc_int(0x0001).invokestatic("java/util/Arrays", "binarySearch", "([CIIC)I")
    c.ldc_int(-2).branch(OP_IF_ICMPNE, "f26_c")
    c.op(OP_ALOAD_0).iconst(1).iconst(4).ldc_int(0xFFFF).invokestatic("java/util/Arrays", "binarySearch", "([CIIC)I")
    c.ldc_int(-5).branch(OP_IF_ICMPNE, "f26_c")
    c.op(OP_ALOAD_0).iconst(2).iconst(2).ldc_int(ord('d')).invokestatic("java/util/Arrays", "binarySearch", "([CIIC)I")
    c.ldc_int(-3).branch(OP_IF_ICMPNE, "f26_c")

    c.iconst(1).op(OP_IRETURN)
    c.label("f26_c").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysSortSearchCharTest", "()I", 6, 1, c)

    # 3. arraysSortSearchByteTest()I -> 1 (verifies signed 8-bit ordering!)
    c = CodeBuilder(cb)
    mk_byte_arr(c, [])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([B)V")
    assert_arr_eq(c, 0, mk_byte_arr, [], "([B[B)Z", "f26_b")
    c.op(OP_ALOAD_0).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([BB)I")
    c.ldc_int(-1).branch(OP_IF_ICMPNE, "f26_b")

    b_in = [127, -1, 0, -128, 42, -1, 1]
    b_exp = [-128, -1, -1, 0, 1, 42, 127]
    mk_byte_arr(c, b_in)
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([B)V")
    assert_arr_eq(c, 0, mk_byte_arr, b_exp, "([B[B)Z", "f26_b")

    c.op(OP_ALOAD_0).ldc_int(-128).invokestatic("java/util/Arrays", "binarySearch", "([BB)I")
    c.branch(OP_IFNE, "f26_b")
    c.op(OP_ALOAD_0).ldc_int(0).invokestatic("java/util/Arrays", "binarySearch", "([BB)I")
    c.ldc_int(3).branch(OP_IF_ICMPNE, "f26_b")
    c.op(OP_ALOAD_0).ldc_int(127).invokestatic("java/util/Arrays", "binarySearch", "([BB)I")
    c.ldc_int(6).branch(OP_IF_ICMPNE, "f26_b")
    c.op(OP_ALOAD_0).ldc_int(-127).invokestatic("java/util/Arrays", "binarySearch", "([BB)I")
    c.ldc_int(-2).branch(OP_IF_ICMPNE, "f26_b")
    c.op(OP_ALOAD_0).ldc_int(50).invokestatic("java/util/Arrays", "binarySearch", "([BB)I")
    c.ldc_int(-7).branch(OP_IF_ICMPNE, "f26_b")

    # Range sort & search
    mk_byte_arr(c, [100, 50, -50, 0, -100, 12])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).iconst(5).invokestatic("java/util/Arrays", "sort", "([BII)V")
    assert_arr_eq(c, 0, mk_byte_arr, [100, -100, -50, 0, 50, 12], "([B[B)Z", "f26_b")
    c.op(OP_ALOAD_0).iconst(1).iconst(5).ldc_int(-50).invokestatic("java/util/Arrays", "binarySearch", "([BIIB)I")
    c.ldc_int(2).branch(OP_IF_ICMPNE, "f26_b")
    c.op(OP_ALOAD_0).iconst(1).iconst(5).ldc_int(100).invokestatic("java/util/Arrays", "binarySearch", "([BIIB)I")
    c.ldc_int(-6).branch(OP_IF_ICMPNE, "f26_b")
    c.op(OP_ALOAD_0).iconst(2).iconst(2).ldc_int(-50).invokestatic("java/util/Arrays", "binarySearch", "([BIIB)I")
    c.ldc_int(-3).branch(OP_IF_ICMPNE, "f26_b")

    c.iconst(1).op(OP_IRETURN)
    c.label("f26_b").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysSortSearchByteTest", "()I", 6, 1, c)

    # 4. arraysSortSearchShortTest()I -> 1 (verifies signed 16-bit ordering!)
    c = CodeBuilder(cb)
    mk_short_arr(c, [])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([S)V")
    assert_arr_eq(c, 0, mk_short_arr, [], "([S[S)Z", "f26_s")
    c.op(OP_ALOAD_0).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([SS)I")
    c.ldc_int(-1).branch(OP_IF_ICMPNE, "f26_s")

    s_in = [32767, -1, 0, -32768, 1234, -1, 1, -500]
    s_exp = [-32768, -500, -1, -1, 0, 1, 1234, 32767]
    mk_short_arr(c, s_in)
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokestatic("java/util/Arrays", "sort", "([S)V")
    assert_arr_eq(c, 0, mk_short_arr, s_exp, "([S[S)Z", "f26_s")

    c.op(OP_ALOAD_0).ldc_int(-32768).invokestatic("java/util/Arrays", "binarySearch", "([SS)I")
    c.branch(OP_IFNE, "f26_s")
    c.op(OP_ALOAD_0).ldc_int(0).invokestatic("java/util/Arrays", "binarySearch", "([SS)I")
    c.ldc_int(4).branch(OP_IF_ICMPNE, "f26_s")
    c.op(OP_ALOAD_0).ldc_int(32767).invokestatic("java/util/Arrays", "binarySearch", "([SS)I")
    c.ldc_int(7).branch(OP_IF_ICMPNE, "f26_s")
    c.op(OP_ALOAD_0).ldc_int(-32767).invokestatic("java/util/Arrays", "binarySearch", "([SS)I")
    c.ldc_int(-2).branch(OP_IF_ICMPNE, "f26_s")
    c.op(OP_ALOAD_0).ldc_int(2000).invokestatic("java/util/Arrays", "binarySearch", "([SS)I")
    c.ldc_int(-8).branch(OP_IF_ICMPNE, "f26_s")

    # Range sort & search
    mk_short_arr(c, [30000, 1000, -2000, 0, -30000, 5])
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).iconst(1).iconst(5).invokestatic("java/util/Arrays", "sort", "([SII)V")
    assert_arr_eq(c, 0, mk_short_arr, [30000, -30000, -2000, 0, 1000, 5], "([S[S)Z", "f26_s")
    c.op(OP_ALOAD_0).iconst(1).iconst(5).ldc_int(-2000).invokestatic("java/util/Arrays", "binarySearch", "([SIIS)I")
    c.ldc_int(2).branch(OP_IF_ICMPNE, "f26_s")
    c.op(OP_ALOAD_0).iconst(1).iconst(5).ldc_int(30000).invokestatic("java/util/Arrays", "binarySearch", "([SIIS)I")
    c.ldc_int(-6).branch(OP_IF_ICMPNE, "f26_s")
    c.op(OP_ALOAD_0).iconst(2).iconst(2).ldc_int(-2000).invokestatic("java/util/Arrays", "binarySearch", "([SIIS)I")
    c.ldc_int(-3).branch(OP_IF_ICMPNE, "f26_s")

    c.iconst(1).op(OP_IRETURN)
    c.label("f26_s").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysSortSearchShortTest", "()I", 6, 1, c)

    # 5. stringCompareToIgnoreCaseTest()I -> 1
    c = CodeBuilder(cb)
    cmp_cases = [
        ("abc", "ABC", 0),
        ("", "", 0),
        ("Hello", "hELLo", 0),
        ("abc", "abd", -1),
        ("abd", "abc", 1),
        ("ABC", "ab", 1),
        ("a", "ABC", -2),
        ("", "x", -1),
        ("xy", "", 2),
        # Java SE upper-then-lower folding edge cases (ASCII 0x5B..0x60 between 'Z' and 'a'):
        ("A", "_", 2),
        ("_", "A", -2),
        ("A", "`", 1),
        ("Z", "[", 31),
        ("[", "Z", -31),
        ("z", "_", 27),
        # Non-ASCII BMP uses ASCII-only folding (consistent with equalsIgnoreCase):
        ("caf\u00e9", "CAF\u00e9", 0),
    ]
    for a, b, exp in cmp_cases:
        c.ldc_str(a).ldc_str(b)
        c.invokevirtual("java/lang/String", "compareToIgnoreCase", "(Ljava/lang/String;)I")
        if exp == 0:
            c.branch(OP_IFNE, "f26_cmp")
        else:
            c.ldc_int(exp).branch(OP_IF_ICMPNE, "f26_cmp")

    # Embedded NUL in MUTF-8
    mk_nul_str(c, ["A", 0, "b"])
    mk_nul_str(c, ["a", 0, "B"])
    c.invokevirtual("java/lang/String", "compareToIgnoreCase", "(Ljava/lang/String;)I")
    c.branch(OP_IFNE, "f26_cmp")

    mk_nul_str(c, ["a", 0])
    mk_nul_str(c, ["A", 1])
    c.invokevirtual("java/lang/String", "compareToIgnoreCase", "(Ljava/lang/String;)I")
    c.ldc_int(-1).branch(OP_IF_ICMPNE, "f26_cmp")

    c.iconst(1).op(OP_IRETURN)
    c.label("f26_cmp").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringCompareToIgnoreCaseTest", "()I", 4, 0, c)

    # 6. wave26ErrorsCaught()I -> 16383 (14-bit error & precedence matrix)
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_0)

    catch_bit(c, "java/lang/NullPointerException", 0, "e26_0",
              lambda k: k.op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "sort", "([J)V"))
    catch_bit(c, "java/lang/NullPointerException", 1, "e26_1",
              lambda k: k.op(OP_ACONST_NULL).iconst(5).iconst(1).invokestatic("java/util/Arrays", "sort", "([JII)V"))
    catch_bit(c, "java/lang/IllegalArgumentException", 2, "e26_2",
              lambda k: k.iconst(3).u1(OP_NEWARRAY, T_LONG).iconst(2).iconst(1).invokestatic("java/util/Arrays", "sort", "([JII)V"))
    catch_bit(c, "java/lang/ArrayIndexOutOfBoundsException", 3, "e26_3",
              lambda k: k.iconst(3).u1(OP_NEWARRAY, T_LONG).iconst(-1).iconst(2).invokestatic("java/util/Arrays", "sort", "([JII)V"))
    catch_bit(c, "java/lang/ArrayIndexOutOfBoundsException", 4, "e26_4",
              lambda k: k.iconst(3).u1(OP_NEWARRAY, T_LONG).iconst(0).iconst(4).invokestatic("java/util/Arrays", "sort", "([JII)V"))
    catch_bit(c, "java/lang/NullPointerException", 5, "e26_5",
              lambda k: k.op(OP_ACONST_NULL).ldc_int(ord('a')).invokestatic("java/util/Arrays", "binarySearch", "([CC)I").op(OP_POP))
    catch_bit(c, "java/lang/IllegalArgumentException", 6, "e26_6",
              lambda k: k.iconst(3).u1(OP_NEWARRAY, T_CHAR).iconst(2).iconst(1).ldc_int(ord('a')).invokestatic("java/util/Arrays", "binarySearch", "([CIIC)I").op(OP_POP))
    catch_bit(c, "java/lang/ArrayIndexOutOfBoundsException", 7, "e26_7",
              lambda k: k.iconst(3).u1(OP_NEWARRAY, T_CHAR).iconst(-1).iconst(2).ldc_int(ord('a')).invokestatic("java/util/Arrays", "binarySearch", "([CIIC)I").op(OP_POP))
    catch_bit(c, "java/lang/ArrayIndexOutOfBoundsException", 8, "e26_8",
              lambda k: k.iconst(3).u1(OP_NEWARRAY, T_BYTE).iconst(0).iconst(4).iconst(1).invokestatic("java/util/Arrays", "binarySearch", "([BIIB)I").op(OP_POP))
    catch_bit(c, "java/lang/NullPointerException", 9, "e26_9",
              lambda k: k.op(OP_ACONST_NULL).iconst(1).invokestatic("java/util/Arrays", "binarySearch", "([BB)I").op(OP_POP))
    catch_bit(c, "java/lang/IllegalArgumentException", 10, "e26_10",
              lambda k: k.iconst(3).u1(OP_NEWARRAY, T_SHORT).iconst(2).iconst(1).invokestatic("java/util/Arrays", "sort", "([SII)V"))
    catch_bit(c, "java/lang/NullPointerException", 11, "e26_11",
              lambda k: k.op(OP_ACONST_NULL).iconst(0).iconst(5).iconst(1).invokestatic("java/util/Arrays", "binarySearch", "([SIIS)I").op(OP_POP))
    catch_bit(c, "java/lang/NullPointerException", 12, "e26_12",
              lambda k: k.ldc_str("abc").op(OP_ACONST_NULL).invokevirtual("java/lang/String", "compareToIgnoreCase", "(Ljava/lang/String;)I").op(OP_POP))
    catch_bit(c, "java/lang/NullPointerException", 13, "e26_13",
              lambda k: k.op(OP_ACONST_NULL).ldc_str("abc").invokevirtual("java/lang/String", "compareToIgnoreCase", "(Ljava/lang/String;)I").op(OP_POP))

    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "wave26ErrorsCaught", "()I", 6, 1, c)

    return cb.build()


def build_wave26_malformed_ops() -> bytes:
    """Malformed operand types, boolean[]-as-byte[] discrimination, and unknown-method checks for Wave 26."""
    cb = ClassBuilder("Wave26BadOps")

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).invokestatic("java/util/Arrays", "sort", "([B)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sortBoolAsByte", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([BB)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bsearchBoolAsByte", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).invokestatic("java/util/Arrays", "sort", "([J)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sortIntAsLong", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).invokestatic("java/util/Arrays", "sort", "([C)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sortIntAsChar", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).invokestatic("java/util/Arrays", "sort", "([S)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sortIntAsShort", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([JJ)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bsearchLongBadKey", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_CHAR).ldc_long(0).invokestatic("java/util/Arrays", "binarySearch", "([CC)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bsearchCharBadKey", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).ldc_str("x").invokestatic("java/util/Arrays", "binarySearch", "([BB)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bsearchByteBadKey", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_SHORT).ldc_long(0).invokestatic("java/util/Arrays", "binarySearch", "([SS)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bsearchShortBadKey", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).ldc_str("0").iconst(1).invokestatic("java/util/Arrays", "sort", "([JII)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "sortRangeLongBadIdx", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").iconst(1).u1(OP_NEWARRAY, T_INT).invokevirtual("java/lang/String", "compareToIgnoreCase", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "compareToIcNonString", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a").ldc_int(123).invokevirtual("java/lang/String", "compareToIgnoreCase", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "compareToIcIntArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).invokestatic("java/util/Arrays", "sort", "([Z)V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownArraysSortBool", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BOOLEAN).iconst(0).invokestatic("java/util/Arrays", "binarySearch", "([ZZ)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownArraysBsearchBool", "()V", 3, 0, c)

    return cb.build()


def build_wave27_test() -> bytes:
    """Wave 27: Integer/Long radix formatting (toString, toHexString, toBinaryString, toOctalString) and Arrays.equals all primitive overloads."""
    cb = ClassBuilder("Wave27Test")

    def assert_str_eq(c: CodeBuilder, expected: str, fail_lbl: str) -> None:
        c.ldc_str(expected)
        c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, fail_lbl)

    # 1. intRadixFormatTest()I -> 1
    c = CodeBuilder(cb)
    int_radix_cases = [
        # (val, radix, expected)
        (0, 2, "0"),
        (0, 8, "0"),
        (0, 10, "0"),
        (0, 16, "0"),
        (0, 36, "0"),
        (0, 1, "0"),
        (0, 37, "0"),
        (0, -5, "0"),
        (42, 2, "101010"),
        (42, 8, "52"),
        (42, 10, "42"),
        (42, 16, "2a"),
        (42, 36, "16"),
        (-42, 2, "-101010"),
        (-42, 8, "-52"),
        (-42, 10, "-42"),
        (-42, 16, "-2a"),
        (-42, 36, "-16"),
        (255, 16, "ff"),
        (35, 36, "z"),
        (36, 36, "10"),
        (-35, 36, "-z"),
        # Invalid radix defaults to 10
        (255, 1, "255"),
        (255, 0, "255"),
        (255, -10, "255"),
        (255, 37, "255"),
        (255, 100, "255"),
        (255, -2147483648, "255"),
        (255, 2147483647, "255"),
        (-255, 1, "-255"),
        (-255, 37, "-255"),
        # Boundaries
        (2147483647, 10, "2147483647"),
        (2147483647, 16, "7fffffff"),
        (2147483647, 8, "17777777777"),
        (2147483647, 2, "1" * 31),
        (2147483647, 36, "zik0zj"),
        (2147483647, 1, "2147483647"),
        (-2147483648, 10, "-2147483648"),
        (-2147483648, 16, "-80000000"),
        (-2147483648, 8, "-20000000000"),
        (-2147483648, 2, "-1" + "0" * 31),
        (-2147483648, 36, "-zik0zk"),
        (-2147483648, 37, "-2147483648"),
    ]
    for val, radix, expected in int_radix_cases:
        c.ldc_int(val).ldc_int(radix)
        c.invokestatic("java/lang/Integer", "toString", "(II)Ljava/lang/String;")
        assert_str_eq(c, expected, "f27_i")

    int_hex_cases = [
        (0, "0"),
        (1, "1"),
        (15, "f"),
        (16, "10"),
        (0xDEADBEEF, "deadbeef"),
        (-1, "ffffffff"),
        (-2147483648, "80000000"),
        (2147483647, "7fffffff"),
    ]
    for val, expected in int_hex_cases:
        c.ldc_int(val).invokestatic("java/lang/Integer", "toHexString", "(I)Ljava/lang/String;")
        assert_str_eq(c, expected, "f27_i")

    int_bin_cases = [
        (0, "0"),
        (1, "1"),
        (5, "101"),
        (-1, "1" * 32),
        (-2147483648, "1" + "0" * 31),
        (2147483647, "1" * 31),
    ]
    for val, expected in int_bin_cases:
        c.ldc_int(val).invokestatic("java/lang/Integer", "toBinaryString", "(I)Ljava/lang/String;")
        assert_str_eq(c, expected, "f27_i")

    int_oct_cases = [
        (0, "0"),
        (7, "7"),
        (8, "10"),
        (-1, "37777777777"),
        (-2147483648, "20000000000"),
        (2147483647, "17777777777"),
    ]
    for val, expected in int_oct_cases:
        c.ldc_int(val).invokestatic("java/lang/Integer", "toOctalString", "(I)Ljava/lang/String;")
        assert_str_eq(c, expected, "f27_i")

    c.iconst(1).op(OP_IRETURN)
    c.label("f27_i").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intRadixFormatTest", "()I", 4, 0, c)

    # 2. longRadixFormatTest()I -> 1
    c = CodeBuilder(cb)
    long_radix_cases = [
        (0, 2, "0"),
        (0, 8, "0"),
        (0, 10, "0"),
        (0, 16, "0"),
        (0, 36, "0"),
        (0, 1, "0"),
        (0, 37, "0"),
        (42, 2, "101010"),
        (42, 8, "52"),
        (42, 10, "42"),
        (42, 16, "2a"),
        (42, 36, "16"),
        (-42, 2, "-101010"),
        (-42, 16, "-2a"),
        (-42, 36, "-16"),
        # Invalid radix defaults to 10
        (123456789012345, 1, "123456789012345"),
        (123456789012345, 0, "123456789012345"),
        (123456789012345, -1, "123456789012345"),
        (123456789012345, 37, "123456789012345"),
        (123456789012345, 2147483647, "123456789012345"),
        (123456789012345, -2147483648, "123456789012345"),
        (-123456789012345, 37, "-123456789012345"),
        # Boundaries
        (9223372036854775807, 10, "9223372036854775807"),
        (9223372036854775807, 16, "7fffffffffffffff"),
        (9223372036854775807, 8, "777777777777777777777"),
        (9223372036854775807, 2, "1" * 63),
        (9223372036854775807, 36, "1y2p0ij32e8e7"),
        (-9223372036854775808, 10, "-9223372036854775808"),
        (-9223372036854775808, 16, "-8000000000000000"),
        (-9223372036854775808, 8, "-1000000000000000000000"),
        (-9223372036854775808, 2, "-1" + "0" * 63),
        (-9223372036854775808, 36, "-1y2p0ij32e8e8"),
        (-9223372036854775808, 1, "-9223372036854775808"),
    ]
    for val, radix, expected in long_radix_cases:
        c.ldc_long(val).ldc_int(radix)
        c.invokestatic("java/lang/Long", "toString", "(JI)Ljava/lang/String;")
        assert_str_eq(c, expected, "f27_l")

    long_hex_cases = [
        (0, "0"),
        (15, "f"),
        (0x0123456789ABCDEF, "123456789abcdef"),
        (-1, "f" * 16),
        (-9223372036854775808, "8000000000000000"),
        (9223372036854775807, "7fffffffffffffff"),
    ]
    for val, expected in long_hex_cases:
        c.ldc_long(val).invokestatic("java/lang/Long", "toHexString", "(J)Ljava/lang/String;")
        assert_str_eq(c, expected, "f27_l")

    long_bin_cases = [
        (0, "0"),
        (5, "101"),
        (-1, "1" * 64),
        (-9223372036854775808, "1" + "0" * 63),
        (9223372036854775807, "1" * 63),
    ]
    for val, expected in long_bin_cases:
        c.ldc_long(val).invokestatic("java/lang/Long", "toBinaryString", "(J)Ljava/lang/String;")
        assert_str_eq(c, expected, "f27_l")

    long_oct_cases = [
        (0, "0"),
        (8, "10"),
        (-1, "1777777777777777777777"),
        (-9223372036854775808, "1000000000000000000000"),
        (9223372036854775807, "777777777777777777777"),
    ]
    for val, expected in long_oct_cases:
        c.ldc_long(val).invokestatic("java/lang/Long", "toOctalString", "(J)Ljava/lang/String;")
        assert_str_eq(c, expected, "f27_l")

    c.iconst(1).op(OP_IRETURN)
    c.label("f27_l").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longRadixFormatTest", "()I", 5, 0, c)

    # 3. arraysEqualsAllPrimsTest()I -> 1 (verifies all 6 existing Arrays.equals primitive overloads)
    c = CodeBuilder(cb)
    for atype, desc in (
        (T_INT, "([I[I)Z"),
        (T_LONG, "([J[J)Z"),
        (T_CHAR, "([C[C)Z"),
        (T_BYTE, "([B[B)Z"),
        (T_SHORT, "([S[S)Z"),
        (T_BOOLEAN, "([Z[Z)Z"),
    ):
        # null == null -> true
        c.op(OP_ACONST_NULL).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", desc)
        c.branch(OP_IFEQ, "f27_eq")
        # empty == empty -> true, null == empty -> false
        c.iconst(0).u1(OP_NEWARRAY, atype).op(OP_ASTORE_0)
        c.op(OP_ACONST_NULL).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", desc)
        c.branch(OP_IFNE, "f27_eq")
        c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokestatic("java/util/Arrays", "equals", desc)
        c.branch(OP_IFNE, "f27_eq")
        c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokestatic("java/util/Arrays", "equals", desc)
        c.branch(OP_IFEQ, "f27_eq")
        c.op(OP_ALOAD_0).iconst(0).u1(OP_NEWARRAY, atype).invokestatic("java/util/Arrays", "equals", desc)
        c.branch(OP_IFEQ, "f27_eq")
        # length mismatch -> false
        c.op(OP_ALOAD_0).iconst(1).u1(OP_NEWARRAY, atype).invokestatic("java/util/Arrays", "equals", desc)
        c.branch(OP_IFNE, "f27_eq")

    # boolean[] bit-0 masking equality: {1} == {3} and {0} == {2}, {1} != {0}
    c.iconst(1).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_DUP).iconst(0).iconst(1).op(OP_BASTORE).op(OP_ASTORE_0)
    c.iconst(1).u1(OP_NEWARRAY, T_BOOLEAN).op(OP_DUP).iconst(0).iconst(3).op(OP_BASTORE).op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z")
    c.branch(OP_IFEQ, "f27_eq")
    c.op(OP_ALOAD_1).iconst(0).iconst(0).op(OP_BASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokestatic("java/util/Arrays", "equals", "([Z[Z)Z")
    c.branch(OP_IFNE, "f27_eq")

    c.iconst(1).op(OP_IRETURN)
    c.label("f27_eq").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "arraysEqualsAllPrimsTest", "()I", 5, 2, c)

    return cb.build()


def build_wave27_malformed_ops() -> bytes:
    """Malformed operand types and unknown-method checks for Wave 27 Integer/Long radix formatting."""
    cb = ClassBuilder("Wave27BadOps")

    c = CodeBuilder(cb)
    c.ldc_long(1).iconst(10).invokestatic("java/lang/Integer", "toString", "(II)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intToStringLongVal", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).ldc_str("10").invokestatic("java/lang/Integer", "toString", "(II)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intToStringBadRadix", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Integer", "toHexString", "(I)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intToHexLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").invokestatic("java/lang/Integer", "toBinaryString", "(I)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intToBinStrArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Integer", "toOctalString", "(I)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intToOctLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(10).invokestatic("java/lang/Long", "toString", "(JI)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longToStringIntVal", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).ldc_str("10").invokestatic("java/lang/Long", "toString", "(JI)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longToStringBadRadix", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Long", "toHexString", "(J)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longToHexIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").invokestatic("java/lang/Long", "toBinaryString", "(J)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longToBinStrArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Long", "toOctalString", "(J)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longToOctIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "toUnsignedString", "(I)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownIntToUnsignedString", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Long", "toUnsignedString", "(J)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownLongToUnsignedString", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "toString", "(I)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownIntToStringOneArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Long", "toString", "(J)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownLongToStringOneArg", "()V", 3, 0, c)

    return cb.build()


def build_wave28_test() -> bytes:
    """Wave 28: Integer/Long decimal & unsigned formatting and radix parsing."""
    cb = ClassBuilder("Wave28Test")

    def assert_str_eq(c: CodeBuilder, expected: str, fail_lbl: str) -> None:
        c.ldc_str(expected)
        c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, fail_lbl)

    def assert_int_eq(c: CodeBuilder, expected: int, fail_lbl: str) -> None:
        c.ldc_int(expected)
        c.branch(OP_IF_ICMPNE, fail_lbl)

    def assert_long_eq(c: CodeBuilder, expected: int, fail_lbl: str) -> None:
        c.ldc_long(expected)
        c.op(OP_LCMP)
        c.branch(OP_IFNE, fail_lbl)

    int_min = -2147483648
    int_max = 2147483647
    long_min = -9223372036854775808
    long_max = 9223372036854775807

    # 1. intFormatTest()I -> 1
    c = CodeBuilder(cb)
    for val, expected in [
        (0, "0"),
        (1, "1"),
        (-1, "-1"),
        (42, "42"),
        (-42, "-42"),
        (int_max, "2147483647"),
        (int_min, "-2147483648"),
    ]:
        c.ldc_int(val).invokestatic("java/lang/Integer", "toString", "(I)Ljava/lang/String;")
        assert_str_eq(c, expected, "f28_if")

    for val, expected in [
        (0, "0"),
        (1, "1"),
        (42, "42"),
        (-1, "4294967295"),
        (-42, "4294967254"),
        (int_max, "2147483647"),
        (int_min, "2147483648"),
    ]:
        c.ldc_int(val).invokestatic("java/lang/Integer", "toUnsignedString", "(I)Ljava/lang/String;")
        assert_str_eq(c, expected, "f28_if")

    for val, radix, expected in [
        (0, 2, "0"),
        (0, 8, "0"),
        (0, 10, "0"),
        (0, 16, "0"),
        (0, 36, "0"),
        (0, 1, "0"),
        (0, 37, "0"),
        (0, -5, "0"),
        (42, 2, "101010"),
        (42, 36, "16"),
        (-1, 2, "1" * 32),
        (-1, 8, "37777777777"),
        (-1, 10, "4294967295"),
        (-1, 16, "ffffffff"),
        (-1, 36, "1z141z3"),
        (-1, 1, "4294967295"),
        (-1, 0, "4294967295"),
        (-1, -10, "4294967295"),
        (-1, 37, "4294967295"),
        (-1, int_min, "4294967295"),
        (-1, int_max, "4294967295"),
        (-42, 10, "4294967254"),
        (-42, 16, "ffffffd6"),
        (int_min, 2, "1" + "0" * 31),
        (int_min, 8, "20000000000"),
        (int_min, 10, "2147483648"),
        (int_min, 16, "80000000"),
        (int_min, 36, "zik0zk"),
        (int_min, 1, "2147483648"),
        (int_max, 2, "1" * 31),
        (int_max, 8, "17777777777"),
        (int_max, 10, "2147483647"),
        (int_max, 16, "7fffffff"),
        (int_max, 36, "zik0zj"),
        (int_max, 37, "2147483647"),
    ]:
        c.ldc_int(val).ldc_int(radix)
        c.invokestatic("java/lang/Integer", "toUnsignedString", "(II)Ljava/lang/String;")
        assert_str_eq(c, expected, "f28_if")

    c.iconst(1).op(OP_IRETURN)
    c.label("f28_if").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intFormatTest", "()I", 4, 0, c)

    # 2. intParseRadixTest()I -> 1
    c = CodeBuilder(cb)
    for text, radix, expected in [
        ("0", 2, 0),
        ("0", 10, 0),
        ("0", 16, 0),
        ("0", 36, 0),
        ("+0", 10, 0),
        ("-0", 10, 0),
        ("101010", 2, 42),
        ("-101010", 2, -42),
        ("+101010", 2, 42),
        ("0000101", 2, 5),
        ("7fFfFfFf", 16, int_max),
        ("-80000000", 16, int_min),
        ("+7fffffff", 16, int_max),
        ("2147483647", 10, int_max),
        ("-2147483648", 10, int_min),
        ("1" * 31, 2, int_max),
        ("-1" + "0" * 31, 2, int_min),
        ("17777777777", 8, int_max),
        ("-20000000000", 8, int_min),
        ("zik0zj", 36, int_max),
        ("-ZIK0ZK", 36, int_min),
    ]:
        c.ldc_str(text).ldc_int(radix)
        c.invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;I)I")
        assert_int_eq(c, expected, "f28_ip")

    # Round-trip parseInt(toString(val, r), r) == val
    for val in (int_min, 42):
        for r in (2, 8, 10, 16, 36):
            c.ldc_int(val).ldc_int(r)
            c.invokestatic("java/lang/Integer", "toString", "(II)Ljava/lang/String;")
            c.ldc_int(r)
            c.invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;I)I")
            assert_int_eq(c, val, "f28_ip")

    int_bad_cases = [
        (None, 10),
        ("", 10),
        ("+", 10),
        ("-", 10),
        ("0", 1),
        ("0", 0),
        ("0", -10),
        ("0", 37),
        ("0", int_min),
        ("0", int_max),
        ("2", 2),
        ("8", 8),
        ("a", 10),
        ("g", 16),
        (" 1", 10),
        ("1 ", 10),
        ("--1", 10),
        ("+-1", 10),
        ("2147483648", 10),
        ("-2147483649", 10),
        ("80000000", 16),
        ("-80000001", 16),
        ("1" + "0" * 31, 2),
        ("-1" + "0" * 30 + "1", 2),
        ("zik0zk", 36),
        ("-zik0zl", 36),
        ("99999999999999999999", 10),
    ]
    for idx, (text, radix) in enumerate(int_bad_cases):
        s_lbl = f"ip_s_{idx}"
        e_lbl = f"ip_e_{idx}"
        h_lbl = f"ip_h_{idx}"
        n_lbl = f"ip_n_{idx}"
        c.label(s_lbl)
        if text is None:
            c.op(OP_ACONST_NULL)
        else:
            c.ldc_str(text)
        c.ldc_int(radix)
        c.invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;I)I")
        c.op(OP_POP)
        c.label(e_lbl)
        c.branch(OP_GOTO, "f28_ip")
        c.label(h_lbl)
        c.op(OP_POP)
        c.branch(OP_GOTO, n_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, "java/lang/NumberFormatException")
        c.label(n_lbl)

    c.iconst(1).op(OP_IRETURN)
    c.label("f28_ip").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intParseRadixTest", "()I", 4, 0, c)

    # 3. longFormatTest()I -> 1
    c = CodeBuilder(cb)
    for val, expected in [
        (0, "0"),
        (1, "1"),
        (-1, "-1"),
        (42, "42"),
        (-42, "-42"),
        (long_max, "9223372036854775807"),
        (long_min, "-9223372036854775808"),
    ]:
        c.ldc_long(val).invokestatic("java/lang/Long", "toString", "(J)Ljava/lang/String;")
        assert_str_eq(c, expected, "f28_lf")

    for val, expected in [
        (0, "0"),
        (1, "1"),
        (42, "42"),
        (-1, "18446744073709551615"),
        (-42, "18446744073709551574"),
        (long_max, "9223372036854775807"),
        (long_min, "9223372036854775808"),
    ]:
        c.ldc_long(val).invokestatic("java/lang/Long", "toUnsignedString", "(J)Ljava/lang/String;")
        assert_str_eq(c, expected, "f28_lf")

    for val, radix, expected in [
        (0, 2, "0"),
        (0, 8, "0"),
        (0, 10, "0"),
        (0, 16, "0"),
        (0, 36, "0"),
        (0, 1, "0"),
        (0, 37, "0"),
        (0, -5, "0"),
        (-1, 2, "1" * 64),
        (-1, 8, "1777777777777777777777"),
        (-1, 10, "18446744073709551615"),
        (-1, 16, "ffffffffffffffff"),
        (-1, 36, "3w5e11264sgsf"),
        (-1, 1, "18446744073709551615"),
        (-1, 0, "18446744073709551615"),
        (-1, -10, "18446744073709551615"),
        (-1, 37, "18446744073709551615"),
        (-1, int_min, "18446744073709551615"),
        (-1, int_max, "18446744073709551615"),
        (-42, 36, "3w5e11264sgra"),
        (long_min, 2, "1" + "0" * 63),
        (long_min, 8, "1000000000000000000000"),
        (long_min, 10, "9223372036854775808"),
        (long_min, 16, "8000000000000000"),
        (long_min, 36, "1y2p0ij32e8e8"),
        (long_min, 1, "9223372036854775808"),
        (long_max, 2, "1" * 63),
        (long_max, 8, "777777777777777777777"),
        (long_max, 10, "9223372036854775807"),
        (long_max, 16, "7fffffffffffffff"),
        (long_max, 36, "1y2p0ij32e8e7"),
        (long_max, 37, "9223372036854775807"),
    ]:
        c.ldc_long(val).ldc_int(radix)
        c.invokestatic("java/lang/Long", "toUnsignedString", "(JI)Ljava/lang/String;")
        assert_str_eq(c, expected, "f28_lf")

    c.iconst(1).op(OP_IRETURN)
    c.label("f28_lf").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longFormatTest", "()I", 5, 0, c)

    # 4. longParseRadixTest()I -> 1
    c = CodeBuilder(cb)
    for text, radix, expected in [
        ("0", 2, 0),
        ("0", 10, 0),
        ("0", 16, 0),
        ("0", 36, 0),
        ("+0", 10, 0),
        ("-0", 10, 0),
        ("101010", 2, 42),
        ("-101010", 2, -42),
        ("0000101", 2, 5),
        ("7fFfFfFfFfFfFfFf", 16, long_max),
        ("-8000000000000000", 16, long_min),
        ("9223372036854775807", 10, long_max),
        ("-9223372036854775808", 10, long_min),
        ("+9223372036854775807", 10, long_max),
        ("1" * 63, 2, long_max),
        ("-1" + "0" * 63, 2, long_min),
        ("777777777777777777777", 8, long_max),
        ("-1000000000000000000000", 8, long_min),
        ("1y2p0ij32e8e7", 36, long_max),
        ("-1Y2P0IJ32E8E8", 36, long_min),
    ]:
        c.ldc_str(text).ldc_int(radix)
        c.invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;I)J")
        assert_long_eq(c, expected, "f28_lp")

    # Round-trip parseLong(toString(val, r), r) == val
    for val in (long_min, -42):
        for r in (2, 8, 10, 16, 36):
            c.ldc_long(val).ldc_int(r)
            c.invokestatic("java/lang/Long", "toString", "(JI)Ljava/lang/String;")
            c.ldc_int(r)
            c.invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;I)J")
            assert_long_eq(c, val, "f28_lp")

    long_bad_cases = [
        (None, 10),
        ("", 10),
        ("+", 10),
        ("-", 10),
        ("0", 1),
        ("0", 0),
        ("0", -10),
        ("0", 37),
        ("0", int_min),
        ("0", int_max),
        ("2", 2),
        ("8", 8),
        ("a", 10),
        ("g", 16),
        (" 1", 10),
        ("1 ", 10),
        ("--1", 10),
        ("+-1", 10),
        ("9223372036854775808", 10),
        ("-9223372036854775809", 10),
        ("8000000000000000", 16),
        ("-8000000000000001", 16),
        ("1" + "0" * 63, 2),
        ("-1" + "0" * 62 + "1", 2),
        ("1y2p0ij32e8e8", 36),
        ("-1y2p0ij32e8e9", 36),
        ("99999999999999999999999", 10),
    ]
    for idx, (text, radix) in enumerate(long_bad_cases):
        s_lbl = f"lp_s_{idx}"
        e_lbl = f"lp_e_{idx}"
        h_lbl = f"lp_h_{idx}"
        n_lbl = f"lp_n_{idx}"
        c.label(s_lbl)
        if text is None:
            c.op(OP_ACONST_NULL)
        else:
            c.ldc_str(text)
        c.ldc_int(radix)
        c.invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;I)J")
        c.op(OP_POP2)
        c.label(e_lbl)
        c.branch(OP_GOTO, "f28_lp")
        c.label(h_lbl)
        c.op(OP_POP)
        c.branch(OP_GOTO, n_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, "java/lang/NumberFormatException")
        c.label(n_lbl)

    c.iconst(1).op(OP_IRETURN)
    c.label("f28_lp").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longParseRadixTest", "()I", 5, 0, c)

    return cb.build()


def build_wave28_malformed_ops() -> bytes:
    """Malformed operand types and unknown-method checks for Wave 28 Integer/Long APIs."""
    cb = ClassBuilder("Wave28BadOps")

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Integer", "toString", "(I)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intToStringOneLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Integer", "toUnsignedString", "(I)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intToUnsignedStringLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).iconst(10).invokestatic("java/lang/Integer", "toUnsignedString", "(II)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intToUnsignedStringRadixLongVal", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).ldc_str("10").invokestatic("java/lang/Integer", "toUnsignedString", "(II)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intToUnsignedStringRadixBadRadix", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(10).invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intParseRadixIntStrArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").ldc_str("10").invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intParseRadixBadRadixType", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").iconst(10)
    c.invokestatic("java/lang/Integer", "parseInt", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intParseRadixNonStringObj", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Long", "toString", "(J)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longToStringOneIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Long", "toUnsignedString", "(J)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longToUnsignedStringIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(10).invokestatic("java/lang/Long", "toUnsignedString", "(JI)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longToUnsignedStringRadixIntVal", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).ldc_str("10").invokestatic("java/lang/Long", "toUnsignedString", "(JI)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longToUnsignedStringRadixBadRadix", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).iconst(10).invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;I)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longParseRadixIntStrArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").ldc_str("10").invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;I)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longParseRadixBadRadixType", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").iconst(10)
    c.invokestatic("java/lang/Long", "parseLong", "(Ljava/lang/String;I)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longParseRadixNonStringObj", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").iconst(10).invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownIntParseUnsignedInt", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").iconst(10).invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;I)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownLongParseUnsignedLong", "()V", 3, 0, c)

    return cb.build()


def build_wave29_test() -> bytes:
    """Wave 29: Integer/Long unsigned parsing, comparison, division, and remainder."""
    cb = ClassBuilder("Wave29Test")

    def s32(x: int) -> int:
        x &= 0xFFFFFFFF
        return x - 0x100000000 if x & 0x80000000 else x

    def s64(x: int) -> int:
        x &= 0xFFFFFFFFFFFFFFFF
        return x - 0x10000000000000000 if x & 0x8000000000000000 else x

    def assert_int_eq(c: CodeBuilder, expected: int, fail_lbl: str) -> None:
        c.ldc_int(s32(expected))
        c.branch(OP_IF_ICMPNE, fail_lbl)

    def assert_long_eq(c: CodeBuilder, expected: int, fail_lbl: str) -> None:
        c.ldc_long(s64(expected))
        c.op(OP_LCMP)
        c.branch(OP_IFNE, fail_lbl)

    def catch_ex(c: CodeBuilder, idx: str, exc_cls: str, fail_lbl: str, emit_body, is_long: bool) -> None:
        s_lbl = f"s_{idx}"
        e_lbl = f"e_{idx}"
        h_lbl = f"h_{idx}"
        n_lbl = f"n_{idx}"
        c.label(s_lbl)
        emit_body()
        c.op(OP_POP2 if is_long else OP_POP)
        c.label(e_lbl)
        c.branch(OP_GOTO, fail_lbl)
        c.label(h_lbl)
        c.op(OP_POP)
        c.branch(OP_GOTO, n_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, exc_cls)
        c.label(n_lbl)

    int_min = -2147483648
    int_max = 2147483647
    u32_max = 0xFFFFFFFF
    long_min = -9223372036854775808
    long_max = 9223372036854775807
    u64_max = 0xFFFFFFFFFFFFFFFF

    # 1. intUnsignedParseTest()I -> 1
    c = CodeBuilder(cb)
    for text, expected in [
        ("0", 0),
        ("+0", 0),
        ("1", 1),
        ("42", 42),
        ("000042", 42),
        ("2147483647", int_max),
        ("2147483648", int_min),
        ("+2147483648", int_min),
        ("4294967295", u32_max),
        ("+4294967295", u32_max),
        ("00000000000000000004294967295", u32_max),
    ]:
        c.ldc_str(text).invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;)I")
        assert_int_eq(c, expected, "f29_ip")

    for text, radix, expected in [
        ("0", 2, 0),
        ("+0", 2, 0),
        ("0", 36, 0),
        ("101010", 2, 42),
        ("+101010", 2, 42),
        ("1" * 32, 2, u32_max),
        ("1" + "0" * 31, 2, int_min),
        ("37777777777", 8, u32_max),
        ("20000000000", 8, int_min),
        ("fFfFfFfF", 16, u32_max),
        ("+80000000", 16, int_min),
        ("1z141z3", 36, u32_max),
        ("+1Z141Z3", 36, u32_max),
        ("00001Z141z3", 36, u32_max),
        ("zik0zk", 36, int_min),
    ]:
        c.ldc_str(text).ldc_int(radix)
        c.invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;I)I")
        assert_int_eq(c, expected, "f29_ip")

    # Round-trips across radices
    for val in (0, 1, 42, int_max, int_min, -42, -1):
        for r in (2, 8, 10, 16, 36):
            c.ldc_int(val).ldc_int(r)
            c.invokestatic("java/lang/Integer", "toUnsignedString", "(II)Ljava/lang/String;")
            c.ldc_int(r)
            c.invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;I)I")
            assert_int_eq(c, val, "f29_ip")

    # Helper to push "1\u0000" encoded as MUTF-8 (0x31 0xC0 0x80) at runtime without raw 0x00 in CP
    def emit_one_nul(c: CodeBuilder) -> None:
        c.ldc_str("1").iconst(0)
        c.invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;")
        c.invokevirtual("java/lang/String", "concat", "(Ljava/lang/String;)Ljava/lang/String;")

    # Bad 1-arg parseUnsignedInt
    for idx, text in enumerate([None, "", "+", "-", "-0", "-1", "4294967296", "+4294967296", "a", " 1", "1 ", "\x011"]):
        def emit_i1(t=text):
            if t is None:
                c.op(OP_ACONST_NULL)
            elif t == "\x011":
                emit_one_nul(c)
            else:
                c.ldc_str(t)
            c.invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;)I")
        catch_ex(c, f"ui1_{idx}", "java/lang/NumberFormatException", "f29_ip", emit_i1, False)

    # Bad 2-arg parseUnsignedInt
    u32_bad = [
        (None, 10),
        ("", 10),
        ("+", 10),
        ("-", 10),
        ("-0", 10),
        ("-0", 16),
        ("-1", 10),
        ("-1", 2),
        ("-2147483648", 10),
        ("++1", 10),
        ("+-1", 10),
        ("-+1", 10),
        (" 1", 10),
        ("1 ", 10),
        ("\t1", 10),
        ("\x011", 10),
        ("1_0", 10),
        ("a", 10),
        ("2", 2),
        ("8", 8),
        ("g", 16),
        ("0", 1),
        ("0", 0),
        ("0", -10),
        ("0", 37),
        ("0", int_min),
        ("0", int_max),
        ("4294967296", 10),
        ("+4294967296", 10),
        ("100000000", 16),
        ("1" + "0" * 32, 2),
        ("40000000000", 8),
        ("1z141z4", 36),
        ("99999999999999999999", 10),
    ]
    for idx, (text, radix) in enumerate(u32_bad):
        def emit_i2(t=text, r=radix):
            if t is None:
                c.op(OP_ACONST_NULL)
            elif t == "\x011":
                emit_one_nul(c)
            else:
                c.ldc_str(t)
            c.ldc_int(r)
            c.invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;I)I")
        catch_ex(c, f"ui2_{idx}", "java/lang/NumberFormatException", "f29_ip", emit_i2, False)

    c.iconst(1).op(OP_IRETURN)
    c.label("f29_ip").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intUnsignedParseTest", "()I", 4, 0, c)

    # 2. intUnsignedOpsTest()I -> 1
    c = CodeBuilder(cb)
    i_vals = [0, 1, 42, int_max, int_min, -42, -2, -1]
    for a in i_vals:
        ua = a & 0xFFFFFFFF
        for b in i_vals:
            ub = b & 0xFFFFFFFF
            want = -1 if ua < ub else (1 if ua > ub else 0)
            c.ldc_int(a).ldc_int(b)
            c.invokestatic("java/lang/Integer", "compareUnsigned", "(II)I")
            assert_int_eq(c, want, "f29_io")

    for a, b in [
        (0, 1),
        (42, 5),
        (int_max, 1),
        (int_max, 2),
        (int_min, 1),
        (int_min, 2),
        (int_min, 3),
        (int_min, -1),
        (int_min, int_min),
        (-2, -1),
        (-1, 1),
        (-1, 2),
        (-1, 10),
        (-1, int_max),
        (-1, int_min),
        (-1, -1),
    ]:
        ua = a & 0xFFFFFFFF
        ub = b & 0xFFFFFFFF
        q = ua // ub
        rem = ua % ub
        c.ldc_int(a).ldc_int(b)
        c.invokestatic("java/lang/Integer", "divideUnsigned", "(II)I")
        assert_int_eq(c, q, "f29_io")
        c.ldc_int(a).ldc_int(b)
        c.invokestatic("java/lang/Integer", "remainderUnsigned", "(II)I")
        assert_int_eq(c, rem, "f29_io")

    for idx, x in enumerate([0, 1, -1, int_min]):
        def emit_id(v=x):
            c.ldc_int(v).iconst(0).invokestatic("java/lang/Integer", "divideUnsigned", "(II)I")
        catch_ex(c, f"id0_{idx}", "java/lang/ArithmeticException", "f29_io", emit_id, False)
        def emit_ir(v=x):
            c.ldc_int(v).iconst(0).invokestatic("java/lang/Integer", "remainderUnsigned", "(II)I")
        catch_ex(c, f"ir0_{idx}", "java/lang/ArithmeticException", "f29_io", emit_ir, False)

    c.iconst(1).op(OP_IRETURN)
    c.label("f29_io").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intUnsignedOpsTest", "()I", 4, 0, c)

    # 3. longUnsignedParseTest()I -> 1
    c = CodeBuilder(cb)
    for text, expected in [
        ("0", 0),
        ("+0", 0),
        ("1", 1),
        ("42", 42),
        ("000042", 42),
        ("9223372036854775807", long_max),
        ("9223372036854775808", long_min),
        ("+9223372036854775808", long_min),
        ("18446744073709551615", u64_max),
        ("+18446744073709551615", u64_max),
        ("000000000000000000018446744073709551615", u64_max),
    ]:
        c.ldc_str(text).invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;)J")
        assert_long_eq(c, expected, "f29_lp")

    for text, radix, expected in [
        ("0", 2, 0),
        ("+0", 2, 0),
        ("0", 36, 0),
        ("101010", 2, 42),
        ("+101010", 2, 42),
        ("1" * 64, 2, u64_max),
        ("1" + "0" * 63, 2, long_min),
        ("1777777777777777777777", 8, u64_max),
        ("1000000000000000000000", 8, long_min),
        ("fFfFfFfFfFfFfFfF", 16, u64_max),
        ("+8000000000000000", 16, long_min),
        ("3w5e11264sgsf", 36, u64_max),
        ("+3W5E11264SGSF", 36, u64_max),
        ("00003W5e11264sgsf", 36, u64_max),
        ("1y2p0ij32e8e8", 36, long_min),
    ]:
        c.ldc_str(text).ldc_int(radix)
        c.invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;I)J")
        assert_long_eq(c, expected, "f29_lp")

    # Round-trips across radices
    for val in (0, 1, 42, long_max, long_min, -42, -1):
        for r in (2, 8, 10, 16, 36):
            c.ldc_long(val).ldc_int(r)
            c.invokestatic("java/lang/Long", "toUnsignedString", "(JI)Ljava/lang/String;")
            c.ldc_int(r)
            c.invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;I)J")
            assert_long_eq(c, val, "f29_lp")

    # Bad 1-arg parseUnsignedLong
    for idx, text in enumerate([None, "", "+", "-", "-0", "-1", "18446744073709551616", "+18446744073709551616", "a", " 1", "1 ", "\x011"]):
        def emit_l1(t=text):
            if t is None:
                c.op(OP_ACONST_NULL)
            elif t == "\x011":
                emit_one_nul(c)
            else:
                c.ldc_str(t)
            c.invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;)J")
        catch_ex(c, f"ul1_{idx}", "java/lang/NumberFormatException", "f29_lp", emit_l1, True)

    # Bad 2-arg parseUnsignedLong
    u64_bad = [
        (None, 10),
        ("", 10),
        ("+", 10),
        ("-", 10),
        ("-0", 10),
        ("-0", 16),
        ("-1", 10),
        ("-1", 2),
        ("-9223372036854775808", 10),
        ("++1", 10),
        ("+-1", 10),
        ("-+1", 10),
        (" 1", 10),
        ("1 ", 10),
        ("\t1", 10),
        ("\x011", 10),
        ("1_0", 10),
        ("a", 10),
        ("2", 2),
        ("8", 8),
        ("g", 16),
        ("0", 1),
        ("0", 0),
        ("0", -10),
        ("0", 37),
        ("0", int_min),
        ("0", int_max),
        ("18446744073709551616", 10),
        ("+18446744073709551616", 10),
        ("10000000000000000", 16),
        ("1" + "0" * 64, 2),
        ("2000000000000000000000", 8),
        ("3w5e11264sgsg", 36),
        ("99999999999999999999999", 10),
    ]
    for idx, (text, radix) in enumerate(u64_bad):
        def emit_l2(t=text, r=radix):
            if t is None:
                c.op(OP_ACONST_NULL)
            elif t == "\x011":
                emit_one_nul(c)
            else:
                c.ldc_str(t)
            c.ldc_int(r)
            c.invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;I)J")
        catch_ex(c, f"ul2_{idx}", "java/lang/NumberFormatException", "f29_lp", emit_l2, True)

    c.iconst(1).op(OP_IRETURN)
    c.label("f29_lp").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longUnsignedParseTest", "()I", 5, 0, c)

    # 4. longUnsignedOpsTest()I -> 1
    c = CodeBuilder(cb)
    l_vals = [0, 1, 42, long_max, long_min, -42, -2, -1]
    for a in l_vals:
        ua = a & 0xFFFFFFFFFFFFFFFF
        for b in l_vals:
            ub = b & 0xFFFFFFFFFFFFFFFF
            want = -1 if ua < ub else (1 if ua > ub else 0)
            c.ldc_long(a).ldc_long(b)
            c.invokestatic("java/lang/Long", "compareUnsigned", "(JJ)I")
            assert_int_eq(c, want, "f29_lo")

    for a, b in [
        (0, 1),
        (42, 5),
        (long_max, 1),
        (long_max, 2),
        (long_min, 1),
        (long_min, 2),
        (long_min, 3),
        (long_min, -1),
        (long_min, long_min),
        (-2, -1),
        (-1, 1),
        (-1, 2),
        (-1, 10),
        (-1, long_max),
        (-1, long_min),
        (-1, -1),
    ]:
        ua = a & 0xFFFFFFFFFFFFFFFF
        ub = b & 0xFFFFFFFFFFFFFFFF
        q = ua // ub
        rem = ua % ub
        c.ldc_long(a).ldc_long(b)
        c.invokestatic("java/lang/Long", "divideUnsigned", "(JJ)J")
        assert_long_eq(c, q, "f29_lo")
        c.ldc_long(a).ldc_long(b)
        c.invokestatic("java/lang/Long", "remainderUnsigned", "(JJ)J")
        assert_long_eq(c, rem, "f29_lo")

    for idx, x in enumerate([0, 1, -1, long_min]):
        def emit_ld(v=x):
            c.ldc_long(v).ldc_long(0).invokestatic("java/lang/Long", "divideUnsigned", "(JJ)J")
        catch_ex(c, f"ld0_{idx}", "java/lang/ArithmeticException", "f29_lo", emit_ld, True)
        def emit_lr(v=x):
            c.ldc_long(v).ldc_long(0).invokestatic("java/lang/Long", "remainderUnsigned", "(JJ)J")
        catch_ex(c, f"lr0_{idx}", "java/lang/ArithmeticException", "f29_lo", emit_lr, True)

    c.iconst(1).op(OP_IRETURN)
    c.label("f29_lo").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longUnsignedOpsTest", "()I", 5, 0, c)

    return cb.build()


def build_wave29_malformed_ops() -> bytes:
    """Malformed operand types and unknown-method checks for Wave 29 unsigned Integer/Long APIs."""
    cb = ClassBuilder("Wave29BadOps")

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intParseUintOneIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intParseUintOneNonStr", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").ldc_str("10").invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intParseUintRadixBadRadix", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).iconst(2).invokestatic("java/lang/Integer", "compareUnsigned", "(II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intCompareUintLongArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).ldc_long(2).invokestatic("java/lang/Integer", "divideUnsigned", "(II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intDivideUintLongArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").iconst(2).invokestatic("java/lang/Integer", "remainderUnsigned", "(II)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intRemUintStrArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longParseUlongOneIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longParseUlongOneNonStr", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").ldc_str("10").invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;I)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longParseUlongRadixBadRadix", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).ldc_long(2).invokestatic("java/lang/Long", "compareUnsigned", "(JJ)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longCompareUintIntArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).iconst(2).invokestatic("java/lang/Long", "divideUnsigned", "(JJ)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longDivideUintIntArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").ldc_long(2).invokestatic("java/lang/Long", "remainderUnsigned", "(JJ)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longRemUintStrArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").iconst(0).iconst(1).iconst(10).invokestatic("java/lang/Integer", "parseUnsignedInt", "(Ljava/lang/String;III)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownIntParseUintSlice", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").iconst(0).iconst(1).iconst(10).invokestatic("java/lang/Long", "parseUnsignedLong", "(Ljava/lang/String;III)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownLongParseUlongSlice", "()V", 5, 0, c)

    c = CodeBuilder(cb)
    c.iconst(4).iconst(2).invokestatic("java/lang/Integer", "divideUnsigned", "(II)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownIntDivUintBadRet", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(4).ldc_long(2).invokestatic("java/lang/Long", "divideUnsigned", "(JJ)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownLongDivUintBadRet", "()V", 5, 0, c)

    return cb.build()


def build_wave30_test() -> bytes:
    """Test Wave 30 boxed primitives: Integer, Long, Boolean, Byte, Short, Character, Number."""
    cb = ClassBuilder("Wave30Test")

    def s32(x: int) -> int:
        x &= 0xFFFFFFFF
        return x - 0x100000000 if x & 0x80000000 else x

    def s16(x: int) -> int:
        x &= 0xFFFF
        return x - 0x10000 if x & 0x8000 else x

    def s8(x: int) -> int:
        x &= 0xFF
        return x - 0x100 if x & 0x80 else x

    def s64(x: int) -> int:
        x &= 0xFFFFFFFFFFFFFFFF
        return x - 0x10000000000000000 if x & 0x8000000000000000 else x

    def assert_int_eq(c: CodeBuilder, expected: int, fail_lbl: str) -> None:
        c.ldc_int(s32(expected))
        c.branch(OP_IF_ICMPNE, fail_lbl)

    def assert_long_eq(c: CodeBuilder, expected: int, fail_lbl: str) -> None:
        c.ldc_long(s64(expected))
        c.op(OP_LCMP)
        c.branch(OP_IFNE, fail_lbl)

    def assert_str_eq(c: CodeBuilder, expected: str, fail_lbl: str) -> None:
        c.ldc_str(expected)
        c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, fail_lbl)

    def catch_ex(c: CodeBuilder, idx: str, exc_cls: str, fail_lbl: str, emit_body) -> None:
        s_lbl = f"s_{idx}"
        e_lbl = f"e_{idx}"
        h_lbl = f"h_{idx}"
        n_lbl = f"n_{idx}"
        c.label(s_lbl)
        emit_body()
        c.op(OP_POP)
        c.label(e_lbl)
        c.branch(OP_GOTO, fail_lbl)
        c.label(h_lbl)
        c.op(OP_POP)
        c.branch(OP_GOTO, n_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, exc_cls)
        c.label(n_lbl)

    int_min = -2147483648
    int_max = 2147483647
    long_min = -9223372036854775808
    long_max = 9223372036854775807

    # 1. integerBoxingTest()I -> 1
    c = CodeBuilder(cb)
    for v in (0, 1, -1, -128, 127, -129, 128, 1000, 0x12345678, int_max, int_min):
        c.ldc_int(v).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
        c.op(OP_ASTORE_0)
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Integer", "intValue", "()I")
        assert_int_eq(c, v, "f30_i")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Integer", "longValue", "()J")
        assert_long_eq(c, v, "f30_i")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Integer", "shortValue", "()S")
        assert_int_eq(c, s16(v), "f30_i")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Integer", "byteValue", "()B")
        assert_int_eq(c, s8(v), "f30_i")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Integer", "hashCode", "()I")
        assert_int_eq(c, v, "f30_i")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Object", "hashCode", "()I")
        assert_int_eq(c, v, "f30_i")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Integer", "toString", "()Ljava/lang/String;")
        assert_str_eq(c, str(v), "f30_i")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Object", "toString", "()Ljava/lang/String;")
        assert_str_eq(c, str(v), "f30_i")
        # Polymorphic Number dispatch + instanceof
        c.op(OP_ALOAD_0).instanceof("java/lang/Number").branch(OP_IFEQ, "f30_i")
        c.op(OP_ALOAD_0).instanceof("java/lang/Object").branch(OP_IFEQ, "f30_i")
        c.op(OP_ALOAD_0).instanceof("java/lang/Integer").branch(OP_IFEQ, "f30_i")
        c.op(OP_ALOAD_0).instanceof("java/lang/Long").branch(OP_IFNE, "f30_i")
        c.op(OP_ALOAD_0).checkcast("java/lang/Number").invokevirtual("java/lang/Number", "intValue", "()I")
        assert_int_eq(c, v, "f30_i")
        c.op(OP_ALOAD_0).checkcast("java/lang/Number").invokevirtual("java/lang/Number", "longValue", "()J")
        assert_long_eq(c, v, "f30_i")
        c.op(OP_ALOAD_0).checkcast("java/lang/Number").invokevirtual("java/lang/Number", "shortValue", "()S")
        assert_int_eq(c, s16(v), "f30_i")
        c.op(OP_ALOAD_0).checkcast("java/lang/Number").invokevirtual("java/lang/Number", "byteValue", "()B")
        assert_int_eq(c, s8(v), "f30_i")

    # Cache identity: [-128, 127] same ref; outside distinct ref but equals() == true
    for v in (-128, -1, 0, 42, 127):
        c.ldc_int(v).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
        c.ldc_int(v).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
        c.branch(OP_IF_ACMPNE, "f30_i")
    for v in (-129, 128, 1000):
        c.ldc_int(v).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").op(OP_ASTORE_0)
        c.ldc_int(v).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").op(OP_ASTORE_1)
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).branch(OP_IF_ACMPEQ, "f30_i")
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, "f30_i")
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/Object", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, "f30_i")

    # Cross-type and negative equals
    c.ldc_int(42).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_i")
    c.op(OP_ALOAD_0).ldc_int(43).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_i")
    c.op(OP_ALOAD_0).ldc_long(42).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;").invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_i")
    c.op(OP_ALOAD_0).ldc_int(42).invokestatic("java/lang/Byte", "valueOf", "(B)Ljava/lang/Byte;").invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_i")
    c.op(OP_ALOAD_0).ldc_int(42).invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;").invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_i")
    c.op(OP_ALOAD_0).ldc_int(42).invokestatic("java/lang/Character", "valueOf", "(C)Ljava/lang/Character;").invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_i")
    c.op(OP_ALOAD_0).ldc_str("42").invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_i")
    c.ldc_int(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").iconst(1).invokestatic("java/lang/Boolean", "valueOf", "(Z)Ljava/lang/Boolean;").invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_i")

    # Integer.valueOf(String) & Integer.valueOf(String, int)
    for text, expected in [("0", 0), ("-1", -1), ("127", 127), ("2147483647", int_max), ("-2147483648", int_min)]:
        c.ldc_str(text).invokestatic("java/lang/Integer", "valueOf", "(Ljava/lang/String;)Ljava/lang/Integer;")
        c.invokevirtual("java/lang/Integer", "intValue", "()I")
        assert_int_eq(c, expected, "f30_i")
    for text, radix, expected in [("1010", 2, 10), ("7f", 16, 127), ("-80000000", 16, int_min), ("z", 36, 35)]:
        c.ldc_str(text).ldc_int(radix).invokestatic("java/lang/Integer", "valueOf", "(Ljava/lang/String;I)Ljava/lang/Integer;")
        c.invokevirtual("java/lang/Integer", "intValue", "()I")
        assert_int_eq(c, expected, "f30_i")
    for idx, text in enumerate([None, "", "2147483648", "xyz"]):
        def emit_iv1(t=text):
            if t is None:
                c.op(OP_ACONST_NULL)
            else:
                c.ldc_str(t)
            c.invokestatic("java/lang/Integer", "valueOf", "(Ljava/lang/String;)Ljava/lang/Integer;")
        catch_ex(c, f"iv1_{idx}", "java/lang/NumberFormatException", "f30_i", emit_iv1)
    for idx, (text, radix) in enumerate([("12", 1), ("12", 37), ("-2147483649", 10)]):
        def emit_iv2(t=text, r=radix):
            c.ldc_str(t).ldc_int(r).invokestatic("java/lang/Integer", "valueOf", "(Ljava/lang/String;I)Ljava/lang/Integer;")
        catch_ex(c, f"iv2_{idx}", "java/lang/NumberFormatException", "f30_i", emit_iv2)

    # Class literals
    c.ldc_class("java/lang/Integer").invokevirtual("java/lang/Class", "getName", "()Ljava/lang/String;")
    assert_str_eq(c, "java.lang.Integer", "f30_i")
    c.ldc_class("java/lang/Number").invokevirtual("java/lang/Class", "getName", "()Ljava/lang/String;")
    assert_str_eq(c, "java.lang.Number", "f30_i")

    c.iconst(1).op(OP_IRETURN)
    c.label("f30_i").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "integerBoxingTest", "()I", 6, 2, c)

    # 2. longBoxingTest()I -> 1
    c = CodeBuilder(cb)
    for v in (0, 1, -1, -128, 127, -129, 128, 1000, 0x0123456789ABCDEF, long_max, long_min):
        u = v & 0xFFFFFFFFFFFFFFFF
        hc = s32(u ^ (u >> 32))
        c.ldc_long(v).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;")
        c.op(OP_ASTORE_0)
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Long", "longValue", "()J")
        assert_long_eq(c, v, "f30_l")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Long", "intValue", "()I")
        assert_int_eq(c, s32(v), "f30_l")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Long", "shortValue", "()S")
        assert_int_eq(c, s16(v), "f30_l")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Long", "byteValue", "()B")
        assert_int_eq(c, s8(v), "f30_l")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Long", "hashCode", "()I")
        assert_int_eq(c, hc, "f30_l")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Object", "hashCode", "()I")
        assert_int_eq(c, hc, "f30_l")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Long", "toString", "()Ljava/lang/String;")
        assert_str_eq(c, str(v), "f30_l")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Object", "toString", "()Ljava/lang/String;")
        assert_str_eq(c, str(v), "f30_l")
        # Polymorphic Number dispatch + instanceof
        c.op(OP_ALOAD_0).instanceof("java/lang/Number").branch(OP_IFEQ, "f30_l")
        c.op(OP_ALOAD_0).instanceof("java/lang/Long").branch(OP_IFEQ, "f30_l")
        c.op(OP_ALOAD_0).instanceof("java/lang/Integer").branch(OP_IFNE, "f30_l")
        c.op(OP_ALOAD_0).checkcast("java/lang/Number").invokevirtual("java/lang/Number", "longValue", "()J")
        assert_long_eq(c, v, "f30_l")
        c.op(OP_ALOAD_0).checkcast("java/lang/Number").invokevirtual("java/lang/Number", "intValue", "()I")
        assert_int_eq(c, s32(v), "f30_l")

    # Cache identity: [-128, 127] same ref; outside distinct ref but equals() == true
    for v in (-128, -1, 0, 42, 127):
        c.ldc_long(v).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;")
        c.ldc_long(v).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;")
        c.branch(OP_IF_ACMPNE, "f30_l")
    for v in (-129, 128, 1000):
        c.ldc_long(v).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;").op(OP_ASTORE_0)
        c.ldc_long(v).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;").op(OP_ASTORE_1)
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).branch(OP_IF_ACMPEQ, "f30_l")
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/Long", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, "f30_l")
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/Object", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, "f30_l")

    # Cross-type and negative equals
    c.ldc_long(42).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokevirtual("java/lang/Long", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_l")
    c.op(OP_ALOAD_0).ldc_long(43).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;").invokevirtual("java/lang/Long", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_l")
    c.op(OP_ALOAD_0).ldc_int(42).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").invokevirtual("java/lang/Long", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_l")
    c.op(OP_ALOAD_0).ldc_str("42").invokevirtual("java/lang/Long", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_l")

    # Long.valueOf(String) & Long.valueOf(String, int)
    for text, expected in [("0", 0), ("-1", -1), ("9223372036854775807", long_max), ("-9223372036854775808", long_min)]:
        c.ldc_str(text).invokestatic("java/lang/Long", "valueOf", "(Ljava/lang/String;)Ljava/lang/Long;")
        c.invokevirtual("java/lang/Long", "longValue", "()J")
        assert_long_eq(c, expected, "f30_l")
    for text, radix, expected in [("101010", 2, 42), ("7fffffffffffffff", 16, long_max), ("-8000000000000000", 16, long_min)]:
        c.ldc_str(text).ldc_int(radix).invokestatic("java/lang/Long", "valueOf", "(Ljava/lang/String;I)Ljava/lang/Long;")
        c.invokevirtual("java/lang/Long", "longValue", "()J")
        assert_long_eq(c, expected, "f30_l")
    for idx, text in enumerate([None, "", "9223372036854775808"]):
        def emit_lv1(t=text):
            if t is None:
                c.op(OP_ACONST_NULL)
            else:
                c.ldc_str(t)
            c.invokestatic("java/lang/Long", "valueOf", "(Ljava/lang/String;)Ljava/lang/Long;")
        catch_ex(c, f"lv1_{idx}", "java/lang/NumberFormatException", "f30_l", emit_lv1)
    for idx, (text, radix) in enumerate([("12", 1), ("12", 37)]):
        def emit_lv2(t=text, r=radix):
            c.ldc_str(t).ldc_int(r).invokestatic("java/lang/Long", "valueOf", "(Ljava/lang/String;I)Ljava/lang/Long;")
        catch_ex(c, f"lv2_{idx}", "java/lang/NumberFormatException", "f30_l", emit_lv2)

    c.ldc_class("java/lang/Long").invokevirtual("java/lang/Class", "getName", "()Ljava/lang/String;")
    assert_str_eq(c, "java.lang.Long", "f30_l")

    c.iconst(1).op(OP_IRETURN)
    c.label("f30_l").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longBoxingTest", "()I", 6, 2, c)

    # 3. smallBoxingTest()I -> 1
    c = CodeBuilder(cb)
    # Boolean
    for raw, norm, hc, txt in [(0, 0, 1237, "false"), (1, 1, 1231, "true"), (2, 1, 1231, "true"), (-5, 1, 1231, "true")]:
        c.ldc_int(raw).invokestatic("java/lang/Boolean", "valueOf", "(Z)Ljava/lang/Boolean;").op(OP_ASTORE_0)
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Boolean", "booleanValue", "()Z")
        assert_int_eq(c, norm, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Boolean", "hashCode", "()I")
        assert_int_eq(c, hc, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Object", "hashCode", "()I")
        assert_int_eq(c, hc, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Boolean", "toString", "()Ljava/lang/String;")
        assert_str_eq(c, txt, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Object", "toString", "()Ljava/lang/String;")
        assert_str_eq(c, txt, "f30_s")
        c.op(OP_ALOAD_0).instanceof("java/lang/Number").branch(OP_IFNE, "f30_s")
        c.op(OP_ALOAD_0).instanceof("java/lang/Boolean").branch(OP_IFEQ, "f30_s")
        c.op(OP_ALOAD_0).instanceof("java/lang/Object").branch(OP_IFEQ, "f30_s")
    c.iconst(1).invokestatic("java/lang/Boolean", "valueOf", "(Z)Ljava/lang/Boolean;").op(OP_ASTORE_0)
    c.ldc_int(2).invokestatic("java/lang/Boolean", "valueOf", "(Z)Ljava/lang/Boolean;").op(OP_ASTORE_1)
    c.iconst(0).invokestatic("java/lang/Boolean", "valueOf", "(Z)Ljava/lang/Boolean;").op(OP_ASTORE_2)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).branch(OP_IF_ACMPNE, "f30_s")
    c.op(OP_ALOAD_0).op(OP_ALOAD_2).branch(OP_IF_ACMPEQ, "f30_s")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/Boolean", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f30_s")
    c.op(OP_ALOAD_0).op(OP_ALOAD_2).invokevirtual("java/lang/Boolean", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_s")
    c.op(OP_ALOAD_0).iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").invokevirtual("java/lang/Boolean", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_s")
    c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokevirtual("java/lang/Boolean", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_s")

    # Byte (including truncation/sign-extension)
    for raw in (-128, -1, 0, 42, 127, 0x1FF, 0x180, 0x17F):
        bv = s8(raw)
        c.ldc_int(raw).invokestatic("java/lang/Byte", "valueOf", "(B)Ljava/lang/Byte;").op(OP_ASTORE_0)
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Byte", "byteValue", "()B")
        assert_int_eq(c, bv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Byte", "shortValue", "()S")
        assert_int_eq(c, bv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Byte", "intValue", "()I")
        assert_int_eq(c, bv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Byte", "longValue", "()J")
        assert_long_eq(c, bv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Byte", "hashCode", "()I")
        assert_int_eq(c, bv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Byte", "toString", "()Ljava/lang/String;")
        assert_str_eq(c, str(bv), "f30_s")
        c.op(OP_ALOAD_0).instanceof("java/lang/Number").branch(OP_IFEQ, "f30_s")
        c.op(OP_ALOAD_0).checkcast("java/lang/Number").invokevirtual("java/lang/Number", "intValue", "()I")
        assert_int_eq(c, bv, "f30_s")
    c.ldc_int(-128).invokestatic("java/lang/Byte", "valueOf", "(B)Ljava/lang/Byte;")
    c.ldc_int(0x180).invokestatic("java/lang/Byte", "valueOf", "(B)Ljava/lang/Byte;")
    c.branch(OP_IF_ACMPNE, "f30_s")
    c.ldc_int(42).invokestatic("java/lang/Byte", "valueOf", "(B)Ljava/lang/Byte;")
    c.ldc_int(42).invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;")
    c.invokevirtual("java/lang/Byte", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_s")

    # Short (including truncation/sign-extension)
    for raw in (-32768, -129, -128, 0, 127, 128, 32767, 0x18000, 0x17FFF, 0x10080):
        sv = s16(raw)
        c.ldc_int(raw).invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;").op(OP_ASTORE_0)
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Short", "shortValue", "()S")
        assert_int_eq(c, sv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Short", "byteValue", "()B")
        assert_int_eq(c, s8(sv), "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Short", "intValue", "()I")
        assert_int_eq(c, sv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Short", "longValue", "()J")
        assert_long_eq(c, sv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Short", "hashCode", "()I")
        assert_int_eq(c, sv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Short", "toString", "()Ljava/lang/String;")
        assert_str_eq(c, str(sv), "f30_s")
        c.op(OP_ALOAD_0).instanceof("java/lang/Number").branch(OP_IFEQ, "f30_s")
    c.ldc_int(127).invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;")
    c.ldc_int(127).invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;")
    c.branch(OP_IF_ACMPNE, "f30_s")
    c.ldc_int(128).invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;").op(OP_ASTORE_0)
    c.ldc_int(128).invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).branch(OP_IF_ACMPEQ, "f30_s")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/Short", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f30_s")
    c.op(OP_ALOAD_0).ldc_int(128).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").invokevirtual("java/lang/Short", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_s")

    # Character (including masking, \u0000 MUTF-8, non-ASCII)
    for raw in (0, 65, 127, 128, 0x00E9, 0xFFFF, 0x10041):
        cv = raw & 0xFFFF
        c.ldc_int(raw).invokestatic("java/lang/Character", "valueOf", "(C)Ljava/lang/Character;").op(OP_ASTORE_0)
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Character", "charValue", "()C")
        assert_int_eq(c, cv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Character", "hashCode", "()I")
        assert_int_eq(c, cv, "f30_s")
        c.op(OP_ALOAD_0).invokevirtual("java/lang/Character", "toString", "()Ljava/lang/String;").op(OP_ASTORE_1)
        c.op(OP_ALOAD_1).invokevirtual("java/lang/String", "length", "()I")
        assert_int_eq(c, 1, "f30_s")
        c.op(OP_ALOAD_1).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C")
        assert_int_eq(c, cv, "f30_s")
        c.op(OP_ALOAD_0).instanceof("java/lang/Number").branch(OP_IFNE, "f30_s")
        c.op(OP_ALOAD_0).instanceof("java/lang/Character").branch(OP_IFEQ, "f30_s")
    c.ldc_int(65).invokestatic("java/lang/Character", "valueOf", "(C)Ljava/lang/Character;")
    c.ldc_int(0x10041).invokestatic("java/lang/Character", "valueOf", "(C)Ljava/lang/Character;")
    c.branch(OP_IF_ACMPNE, "f30_s")
    c.ldc_int(128).invokestatic("java/lang/Character", "valueOf", "(C)Ljava/lang/Character;").op(OP_ASTORE_0)
    c.ldc_int(128).invokestatic("java/lang/Character", "valueOf", "(C)Ljava/lang/Character;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).branch(OP_IF_ACMPEQ, "f30_s")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual("java/lang/Character", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFEQ, "f30_s")
    c.ldc_int(65).invokestatic("java/lang/Character", "valueOf", "(C)Ljava/lang/Character;")
    c.ldc_int(65).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.invokevirtual("java/lang/Character", "equals", "(Ljava/lang/Object;)Z").branch(OP_IFNE, "f30_s")

    # Number[] storing Byte, Short, Integer, Long polymorphically
    c.iconst(4).anewarray("java/lang/Number").op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).iconst(0).ldc_int(-10).invokestatic("java/lang/Byte", "valueOf", "(B)Ljava/lang/Byte;").op(OP_AASTORE)
    c.op(OP_ALOAD_3).iconst(1).ldc_int(300).invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;").op(OP_AASTORE)
    c.op(OP_ALOAD_3).iconst(2).ldc_int(100000).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").op(OP_AASTORE)
    c.op(OP_ALOAD_3).iconst(3).ldc_long(5000000000).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;").op(OP_AASTORE)
    c.op(OP_ALOAD_3).iconst(0).op(OP_AALOAD).invokevirtual("java/lang/Number", "longValue", "()J")
    c.op(OP_ALOAD_3).iconst(1).op(OP_AALOAD).invokevirtual("java/lang/Number", "longValue", "()J").op(OP_LADD)
    c.op(OP_ALOAD_3).iconst(2).op(OP_AALOAD).invokevirtual("java/lang/Number", "longValue", "()J").op(OP_LADD)
    c.op(OP_ALOAD_3).iconst(3).op(OP_AALOAD).invokevirtual("java/lang/Number", "longValue", "()J").op(OP_LADD)
    assert_long_eq(c, -10 + 300 + 100000 + 5000000000, "f30_s")

    # ClassCastException checks
    catch_ex(c, "cc_bn", "java/lang/ClassCastException", "f30_s", lambda: c.iconst(1).invokestatic("java/lang/Boolean", "valueOf", "(Z)Ljava/lang/Boolean;").checkcast("java/lang/Number"))
    catch_ex(c, "cc_cn", "java/lang/ClassCastException", "f30_s", lambda: c.ldc_int(65).invokestatic("java/lang/Character", "valueOf", "(C)Ljava/lang/Character;").checkcast("java/lang/Number"))
    catch_ex(c, "cc_il", "java/lang/ClassCastException", "f30_s", lambda: c.ldc_int(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").checkcast("java/lang/Long"))
    catch_ex(c, "cc_li", "java/lang/ClassCastException", "f30_s", lambda: c.ldc_long(1).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;").checkcast("java/lang/Integer"))
    catch_ex(c, "cc_bs", "java/lang/ClassCastException", "f30_s", lambda: c.ldc_int(1).invokestatic("java/lang/Byte", "valueOf", "(B)Ljava/lang/Byte;").checkcast("java/lang/Short"))

    # Class literals for small wrappers
    for cls_name, want in [
        ("java/lang/Boolean", "java.lang.Boolean"),
        ("java/lang/Byte", "java.lang.Byte"),
        ("java/lang/Short", "java.lang.Short"),
        ("java/lang/Character", "java.lang.Character"),
    ]:
        c.ldc_class(cls_name).invokevirtual("java/lang/Class", "getName", "()Ljava/lang/String;")
        assert_str_eq(c, want, "f30_s")

    c.iconst(1).op(OP_IRETURN)
    c.label("f30_s").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "smallBoxingTest", "()I", 6, 4, c)

    return cb.build()


def build_wave30_malformed_ops() -> bytes:
    """Malformed operand types, forged cross-class virtual calls, and unknown methods for Wave 30."""
    cb = ClassBuilder("Wave30BadOps")

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intValueOfLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longValueOfIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("true").invokestatic("java/lang/Boolean", "valueOf", "(Z)Ljava/lang/Boolean;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "boolValueOfStrArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Byte", "valueOf", "(B)Ljava/lang/Byte;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "byteValueOfLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "shortValueOfStrArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(65).invokestatic("java/lang/Character", "valueOf", "(C)Ljava/lang/Character;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "charValueOfLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(Ljava/lang/String;)Ljava/lang/Integer;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intValueOfStrIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/lang/Integer", "valueOf", "(Ljava/lang/String;)Ljava/lang/Integer;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intValueOfStrNonStr", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").ldc_str("10").invokestatic("java/lang/Integer", "valueOf", "(Ljava/lang/String;I)Ljava/lang/Integer;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intValueOfStrBadRadix", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Long", "valueOf", "(Ljava/lang/String;)Ljava/lang/Long;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longValueOfStrIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/lang/Long", "valueOf", "(Ljava/lang/String;)Ljava/lang/Long;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longValueOfStrNonStr", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").ldc_str("10").invokestatic("java/lang/Long", "valueOf", "(Ljava/lang/String;I)Ljava/lang/Long;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "longValueOfStrBadRadix", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.iconst(1).invokevirtual("java/lang/Integer", "equals", "(Ljava/lang/Object;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intEqualsIntArg", "()V", 3, 0, c)

    # Forged cross-class virtual calls
    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;")
    c.invokevirtual("java/lang/Integer", "intValue", "()I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "forgedIntValueOnLong", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.invokevirtual("java/lang/Boolean", "booleanValue", "()Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "forgedBoolValueOnInt", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Boolean", "valueOf", "(Z)Ljava/lang/Boolean;")
    c.invokevirtual("java/lang/Number", "intValue", "()I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "forgedNumberValueOnBool", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_int(65).invokestatic("java/lang/Short", "valueOf", "(S)Ljava/lang/Short;")
    c.invokevirtual("java/lang/Character", "charValue", "()C").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "forgedCharValueOnShort", "()V", 2, 0, c)

    # Unknown methods / descriptors / constructors
    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)J").op(OP_POP2).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownIntValueOfBadRet", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("true").invokestatic("java/lang/Boolean", "valueOf", "(Ljava/lang/String;)Ljava/lang/Boolean;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownBoolValueOfStr", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/Integer").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "newIntegerUnsupported", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/Number").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "newNumberUnsupported", "()V", 2, 0, c)

    return cb.build()


def build_wave31_test() -> bytes:
    """Test Wave 31: Boolean/Byte/Short/Character static helpers & boxed Comparable.compareTo."""
    cb = ClassBuilder("Wave31Test")

    def s32(x: int) -> int:
        x &= 0xFFFFFFFF
        return x - 0x100000000 if x & 0x80000000 else x

    def assert_int_eq(c: CodeBuilder, expected: int, fail_lbl: str) -> None:
        c.ldc_int(s32(expected))
        c.branch(OP_IF_ICMPNE, fail_lbl)

    def assert_str_eq(c: CodeBuilder, expected: str, fail_lbl: str) -> None:
        c.ldc_str(expected)
        c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
        c.branch(OP_IFEQ, fail_lbl)

    def catch_ex(c: CodeBuilder, idx: str, exc_cls: str, fail_lbl: str, emit_body) -> None:
        s_lbl = f"s_{idx}"
        e_lbl = f"e_{idx}"
        h_lbl = f"h_{idx}"
        n_lbl = f"n_{idx}"
        c.label(s_lbl)
        emit_body()
        c.op(OP_POP)
        c.label(e_lbl)
        c.branch(OP_GOTO, fail_lbl)
        c.label(h_lbl)
        c.op(OP_POP)
        c.branch(OP_GOTO, n_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, exc_cls)
        c.label(n_lbl)

    # 1. smallStaticHelpersTest()I -> 1
    c = CodeBuilder(cb)
    # Boolean.parseBoolean
    for s, want in (
        ("true", 1),
        ("TRUE", 1),
        ("TrUe", 1),
        ("false", 0),
        (" true", 0),
        ("true ", 0),
        ("1", 0),
        ("yes", 0),
        ("", 0),
        ("tru\u00e9", 0),
    ):
        c.ldc_str(s).invokestatic("java/lang/Boolean", "parseBoolean", "(Ljava/lang/String;)Z")
        assert_int_eq(c, want, "f31_s")
    c.op(OP_ACONST_NULL).invokestatic("java/lang/Boolean", "parseBoolean", "(Ljava/lang/String;)Z")
    assert_int_eq(c, 0, "f31_s")

    # Boolean.toString(Z)
    for b, want in ((0, "false"), (1, "true"), (2, "true")):
        c.ldc_int(b).invokestatic("java/lang/Boolean", "toString", "(Z)Ljava/lang/String;")
        assert_str_eq(c, want, "f31_s")

    # Boolean.compare(ZZ)
    for a, b, want in ((0, 0, 0), (1, 1, 0), (0, 1, -1), (1, 0, 1), (2, 1, 0)):
        c.ldc_int(a).ldc_int(b).invokestatic("java/lang/Boolean", "compare", "(ZZ)I")
        assert_int_eq(c, want, "f31_s")

    # Byte.parseByte
    for s, want in (("-128", -128), ("0", 0), ("-0", 0), ("127", 127), ("+42", 42), ("0000127", 127)):
        c.ldc_str(s).invokestatic("java/lang/Byte", "parseByte", "(Ljava/lang/String;)B")
        assert_int_eq(c, want, "f31_s")
    for s, r, want in (
        ("7f", 16, 127),
        ("+7F", 16, 127),
        ("-80", 16, -128),
        ("1111111", 2, 127),
        ("-10000000", 2, -128),
        ("3j", 36, 127),
    ):
        c.ldc_str(s).ldc_int(r).invokestatic("java/lang/Byte", "parseByte", "(Ljava/lang/String;I)B")
        assert_int_eq(c, want, "f31_s")
    for i, s in enumerate(("", "+", "-", "128", "-129", " 1", "1 ")):
        catch_ex(c, f"bn{i}", "java/lang/NumberFormatException", "f31_s",
                 lambda c=c, s=s: c.ldc_str(s).invokestatic("java/lang/Byte", "parseByte", "(Ljava/lang/String;)B"))
    catch_ex(c, "bnull", "java/lang/NumberFormatException", "f31_s",
             lambda c=c: c.op(OP_ACONST_NULL).invokestatic("java/lang/Byte", "parseByte", "(Ljava/lang/String;)B"))
    for i, (s, r) in enumerate((("80", 16), ("-81", 16), ("10", 1), ("10", 37))):
        catch_ex(c, f"br{i}", "java/lang/NumberFormatException", "f31_s",
                 lambda c=c, s=s, r=r: c.ldc_str(s).ldc_int(r).invokestatic("java/lang/Byte", "parseByte", "(Ljava/lang/String;I)B"))

    # Byte.toString(B) & Byte.compare(BB)
    for b, want in ((-128, "-128"), (0, "0"), (127, "127"), (0x100, "0"), (0xFF, "-1")):
        c.ldc_int(b).invokestatic("java/lang/Byte", "toString", "(B)Ljava/lang/String;")
        assert_str_eq(c, want, "f31_s")
    for a, b, want in ((-128, 127, -255), (127, -128, 255), (42, 42, 0), (5, 10, -5), (0xFF, 1, -2)):
        c.ldc_int(a).ldc_int(b).invokestatic("java/lang/Byte", "compare", "(BB)I")
        assert_int_eq(c, want, "f31_s")

    # Short.parseShort
    for s, want in (("-32768", -32768), ("0", 0), ("-0", 0), ("32767", 32767), ("+1234", 1234)):
        c.ldc_str(s).invokestatic("java/lang/Short", "parseShort", "(Ljava/lang/String;)S")
        assert_int_eq(c, want, "f31_s")
    for s, r, want in (("7fff", 16, 32767), ("-8000", 16, -32768), ("pa7", 36, 32767)):
        c.ldc_str(s).ldc_int(r).invokestatic("java/lang/Short", "parseShort", "(Ljava/lang/String;I)S")
        assert_int_eq(c, want, "f31_s")
    for i, s in enumerate(("", "32768", "-32769", " 1")):
        catch_ex(c, f"sn{i}", "java/lang/NumberFormatException", "f31_s",
                 lambda c=c, s=s: c.ldc_str(s).invokestatic("java/lang/Short", "parseShort", "(Ljava/lang/String;)S"))
    catch_ex(c, "snull", "java/lang/NumberFormatException", "f31_s",
             lambda c=c: c.op(OP_ACONST_NULL).invokestatic("java/lang/Short", "parseShort", "(Ljava/lang/String;)S"))
    for i, (s, r) in enumerate((("8000", 16), ("-8001", 16), ("10", 1), ("10", 37))):
        catch_ex(c, f"sr{i}", "java/lang/NumberFormatException", "f31_s",
                 lambda c=c, s=s, r=r: c.ldc_str(s).ldc_int(r).invokestatic("java/lang/Short", "parseShort", "(Ljava/lang/String;I)S"))

    # Short.toString(S) & Short.compare(SS)
    for s, want in ((-32768, "-32768"), (0, "0"), (32767, "32767"), (0x10000, "0"), (0xFFFF, "-1")):
        c.ldc_int(s).invokestatic("java/lang/Short", "toString", "(S)Ljava/lang/String;")
        assert_str_eq(c, want, "f31_s")
    for a, b, want in ((-32768, 32767, -65535), (32767, -32768, 65535), (1234, 1234, 0), (0xFFFF, 1, -2)):
        c.ldc_int(a).ldc_int(b).invokestatic("java/lang/Short", "compare", "(SS)I")
        assert_int_eq(c, want, "f31_s")

    # Character.toString(C) & Character.compare(CC)
    for ch, want in ((ord("A"), "A"), (0x00E9, "\u00e9"), (0x4E2D, "\u4e2d"), (0x10041, "A")):
        c.ldc_int(ch).invokestatic("java/lang/Character", "toString", "(C)Ljava/lang/String;")
        assert_str_eq(c, want, "f31_s")
    c.iconst(0).invokestatic("java/lang/Character", "toString", "(C)Ljava/lang/String;")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "length", "()I")
    assert_int_eq(c, 1, "f31_s")
    c.op(OP_ALOAD_0).iconst(0).invokevirtual("java/lang/String", "charAt", "(I)C")
    assert_int_eq(c, 0, "f31_s")
    c.op(OP_ALOAD_0).iconst(0).invokestatic("java/lang/String", "valueOf", "(C)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "f31_s")
    for a, b, want in ((ord("a"), ord("a"), 0), (ord("A"), ord("a"), -32), (0, 0xFFFF, -65535), (0xFFFF, 0, 65535)):
        c.ldc_int(a).ldc_int(b).invokestatic("java/lang/Character", "compare", "(CC)I")
        assert_int_eq(c, want, "f31_s")

    c.iconst(1).op(OP_IRETURN)
    c.label("f31_s").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "smallStaticHelpersTest", "()I", 6, 2, c)

    # 2. comparableCompareToTest()I -> 1
    c = CodeBuilder(cb)
    # Comparable class literal
    c.ldc_class("java/lang/Comparable")
    c.invokevirtual("java/lang/Class", "getName", "()Ljava/lang/String;")
    assert_str_eq(c, "java.lang.Comparable", "f31_c")

    # Non-Comparable object fails instanceof and invokeinterface
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).instanceof("java/lang/Comparable")
    assert_int_eq(c, 0, "f31_c")
    catch_ex(c, "sb_cast", "java/lang/ClassCastException", "f31_c",
             lambda c=c: c.op(OP_ALOAD_0).checkcast("java/lang/Comparable"))
    catch_ex(c, "sb_icce", "java/lang/IncompatibleClassChangeError", "f31_c",
             lambda c=c: c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I"))

    # Per-wrapper tests: (cls, box_fn, lo, hi, want_lo_hi)
    def box_i(c: CodeBuilder, cls: str, desc: str, v: int) -> None:
        c.ldc_int(v).invokestatic(cls, "valueOf", desc)

    def box_l(c: CodeBuilder, v: int) -> None:
        c.ldc_long(v).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;")

    wrappers = [
        ("java/lang/Boolean",   lambda c, v: box_i(c, "java/lang/Boolean", "(Z)Ljava/lang/Boolean;", v),     0,           1,          -1),
        ("java/lang/Byte",      lambda c, v: box_i(c, "java/lang/Byte", "(B)Ljava/lang/Byte;", v),           -128,        127,        -255),
        ("java/lang/Short",     lambda c, v: box_i(c, "java/lang/Short", "(S)Ljava/lang/Short;", v),         -32768,      32767,      -65535),
        ("java/lang/Character", lambda c, v: box_i(c, "java/lang/Character", "(C)Ljava/lang/Character;", v), 0,           0xFFFF,     -65535),
        ("java/lang/Integer",   lambda c, v: box_i(c, "java/lang/Integer", "(I)Ljava/lang/Integer;", v),     -2147483648, 2147483647, -1),
        ("java/lang/Long",      box_l,                                                                       -9223372036854775808, 9223372036854775807, -1),
    ]
    for wi, (cls, box_fn, lo, hi, want_lt) in enumerate(wrappers):
        exact_desc = f"(L{cls};)I"
        box_fn(c, lo)
        c.op(OP_ASTORE_0)
        box_fn(c, hi)
        c.op(OP_ASTORE_1)

        # instanceof & checkcast Comparable
        c.op(OP_ALOAD_0).instanceof("java/lang/Comparable")
        assert_int_eq(c, 1, "f31_c")
        c.op(OP_ALOAD_0).checkcast("java/lang/Comparable").op(OP_POP)

        # exact compareTo
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual(cls, "compareTo", exact_desc)
        assert_int_eq(c, want_lt, "f31_c")
        c.op(OP_ALOAD_1).op(OP_ALOAD_0).invokevirtual(cls, "compareTo", exact_desc)
        assert_int_eq(c, -want_lt, "f31_c")
        c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokevirtual(cls, "compareTo", exact_desc)
        assert_int_eq(c, 0, "f31_c")

        # bridge compareTo(Object)I via invokevirtual
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokevirtual(cls, "compareTo", "(Ljava/lang/Object;)I")
        assert_int_eq(c, want_lt, "f31_c")
        c.op(OP_ALOAD_1).op(OP_ALOAD_0).invokevirtual(cls, "compareTo", "(Ljava/lang/Object;)I")
        assert_int_eq(c, -want_lt, "f31_c")

        # interface compareTo(Object)I via invokeinterface Comparable
        c.op(OP_ALOAD_0).op(OP_ALOAD_1).invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I")
        assert_int_eq(c, want_lt, "f31_c")
        c.op(OP_ALOAD_1).op(OP_ALOAD_0).invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I")
        assert_int_eq(c, -want_lt, "f31_c")
        c.op(OP_ALOAD_0).op(OP_ALOAD_0).invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I")
        assert_int_eq(c, 0, "f31_c")

        # null -> NPE on all three forms
        catch_ex(c, f"npe_e_{wi}", "java/lang/NullPointerException", "f31_c",
                 lambda c=c, cls=cls, exact_desc=exact_desc: c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokevirtual(cls, "compareTo", exact_desc))
        catch_ex(c, f"npe_b_{wi}", "java/lang/NullPointerException", "f31_c",
                 lambda c=c, cls=cls: c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokevirtual(cls, "compareTo", "(Ljava/lang/Object;)I"))
        catch_ex(c, f"npe_i_{wi}", "java/lang/NullPointerException", "f31_c",
                 lambda c=c: c.op(OP_ALOAD_0).op(OP_ACONST_NULL).invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I"))

        # mismatched type -> ClassCastException on bridge and interface
        mismatch_fn = (lambda cc: box_i(cc, "java/lang/Integer", "(I)Ljava/lang/Integer;", 1)) if cls != "java/lang/Integer" else (lambda cc: box_l(cc, 1))
        mismatch_fn(c)
        c.op(OP_ASTORE_2)
        catch_ex(c, f"cce_b_{wi}", "java/lang/ClassCastException", "f31_c",
                 lambda c=c, cls=cls: c.op(OP_ALOAD_0).op(OP_ALOAD_2).invokevirtual(cls, "compareTo", "(Ljava/lang/Object;)I"))
        catch_ex(c, f"cce_i_{wi}", "java/lang/ClassCastException", "f31_c",
                 lambda c=c: c.op(OP_ALOAD_0).op(OP_ALOAD_2).invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I"))
        catch_ex(c, f"cce_e_{wi}", "java/lang/ClassCastException", "f31_c",
                 lambda c=c, cls=cls, exact_desc=exact_desc: c.op(OP_ALOAD_0).op(OP_ALOAD_2).invokevirtual(cls, "compareTo", exact_desc))

    # Mismatched against String via Comparable
    box_i(c, "java/lang/Integer", "(I)Ljava/lang/Integer;", 42)
    c.op(OP_ASTORE_0)
    catch_ex(c, "cce_str", "java/lang/ClassCastException", "f31_c",
             lambda c=c: c.op(OP_ALOAD_0).ldc_str("42").invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I"))

    c.iconst(1).op(OP_IRETURN)
    c.label("f31_c").iconst(0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "comparableCompareToTest", "()I", 6, 3, c)

    return cb.build()


def build_wave31_malformed_ops() -> bytes:
    """Malformed operand types, forged descriptors, and unknown methods for Wave 31."""
    cb = ClassBuilder("Wave31BadOps")

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Boolean", "parseBoolean", "(Ljava/lang/String;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "boolParseBadArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/lang/Boolean", "parseBoolean", "(Ljava/lang/String;)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "boolParseNonStr", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Boolean", "toString", "(Z)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "boolToStringLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).ldc_long(0).invokestatic("java/lang/Boolean", "compare", "(ZZ)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "boolCompareLongArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Byte", "parseByte", "(Ljava/lang/String;)B").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "byteParseIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/lang/Byte", "parseByte", "(Ljava/lang/String;)B").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "byteParseNonStr", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").ldc_str("10").invokestatic("java/lang/Byte", "parseByte", "(Ljava/lang/String;I)B").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "byteParseBadRadixType", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Byte", "toString", "(B)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "byteToStringLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).ldc_long(2).invokestatic("java/lang/Byte", "compare", "(BB)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "byteCompareLongArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Short", "parseShort", "(Ljava/lang/String;)S").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "shortParseIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V")
    c.invokestatic("java/lang/Short", "parseShort", "(Ljava/lang/String;)S").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "shortParseNonStr", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("1").ldc_str("10").invokestatic("java/lang/Short", "parseShort", "(Ljava/lang/String;I)S").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "shortParseBadRadixType", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Short", "toString", "(S)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "shortToStringLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).ldc_long(2).invokestatic("java/lang/Short", "compare", "(SS)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "shortCompareLongArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(65).invokestatic("java/lang/Character", "toString", "(C)Ljava/lang/String;").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "charToStringLongArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(65).ldc_long(66).invokestatic("java/lang/Character", "compare", "(CC)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "charCompareLongArg", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.iconst(2).invokevirtual("java/lang/Integer", "compareTo", "(Ljava/lang/Integer;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "intCompareToIntArg", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.iconst(2).invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "comparableCompareToIntArg", "()V", 3, 0, c)

    # Forged / unknown descriptors
    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.ldc_long(1).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;")
    c.invokevirtual("java/lang/Integer", "compareTo", "(Ljava/lang/Long;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "forgedIntCompareToLongDesc", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.op(OP_DUP).invokevirtual("java/lang/Number", "compareTo", "(Ljava/lang/Object;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "forgedNumberCompareTo", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_long(1).invokestatic("java/lang/Long", "valueOf", "(J)Ljava/lang/Long;")
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.invokevirtual("java/lang/Integer", "compareTo", "(Ljava/lang/Integer;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "forgedIntCompareToOnLong", "()V", 4, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.invokeinterface("java/lang/Comparable", "foo", "()V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownComparableMethod", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.op(OP_DUP).invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Integer;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownComparableBadDesc", "()V", 3, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("true").ldc_int(10).invokestatic("java/lang/Boolean", "parseBoolean", "(Ljava/lang/String;I)Z").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownBoolParseRadix", "()V", 3, 0, c)

    return cb.build()


def build_array_list() -> bytes:
    """Minimal real bytecode java/util/ArrayList backed by Object[]."""
    cb = ClassBuilder("java/util/ArrayList")
    cb.add_field(ACC_PRIVATE, "data", "[Ljava/lang/Object;")
    cb.add_field(ACC_PRIVATE, "len", "I")

    # <init>()V
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V")
    c.op(OP_ALOAD_0).iconst(4).anewarray("java/lang/Object").putfield("java/util/ArrayList", "data", "[Ljava/lang/Object;")
    c.op(OP_ALOAD_0).iconst(0).putfield("java/util/ArrayList", "len", "I")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "()V", 3, 1, c)

    # size()I
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).getfield("java/util/ArrayList", "len", "I").op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "size", "()I", 1, 1, c)

    # add(Ljava/lang/Object;)Z
    c = CodeBuilder(cb)
    # if (this.len == this.data.length) this.data = Arrays.copyOf(this.data, this.data.length * 2);
    c.op(OP_ALOAD_0).getfield("java/util/ArrayList", "len", "I")
    c.op(OP_ALOAD_0).getfield("java/util/ArrayList", "data", "[Ljava/lang/Object;").op(OP_ARRAYLENGTH)
    c.branch(OP_IF_ICMPNE, "no_grow")
    c.op(OP_ALOAD_0)
    c.op(OP_ALOAD_0).getfield("java/util/ArrayList", "data", "[Ljava/lang/Object;")
    c.op(OP_ALOAD_0).getfield("java/util/ArrayList", "data", "[Ljava/lang/Object;").op(OP_ARRAYLENGTH)
    c.iconst(2).op(OP_IMUL)
    c.invokestatic("java/util/Arrays", "copyOf", "([Ljava/lang/Object;I)[Ljava/lang/Object;")
    c.putfield("java/util/ArrayList", "data", "[Ljava/lang/Object;")
    c.label("no_grow")
    c.op(OP_ALOAD_0).getfield("java/util/ArrayList", "data", "[Ljava/lang/Object;")
    c.op(OP_ALOAD_0).getfield("java/util/ArrayList", "len", "I")
    c.op(OP_ALOAD_1).op(OP_AASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).getfield("java/util/ArrayList", "len", "I").iconst(1).op(OP_IADD)
    c.putfield("java/util/ArrayList", "len", "I")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "add", "(Ljava/lang/Object;)Z", 4, 2, c)

    # get(I)Ljava/lang/Object;
    c = CodeBuilder(cb)
    c.op(OP_ILOAD_1).branch(OP_IFLT, "oob")
    c.op(OP_ILOAD_1).op(OP_ALOAD_0).getfield("java/util/ArrayList", "len", "I")
    c.branch(OP_IF_ICMPGE, "oob")
    c.op(OP_ALOAD_0).getfield("java/util/ArrayList", "data", "[Ljava/lang/Object;")
    c.op(OP_ILOAD_1).op(OP_AALOAD).op(OP_ARETURN)
    c.label("oob")
    c.new("java/lang/ArrayIndexOutOfBoundsException").op(OP_DUP)
    c.invokespecial("java/lang/ArrayIndexOutOfBoundsException", "<init>", "()V").op(OP_ATHROW)
    cb.add_method(ACC_PUBLIC, "get", "(I)Ljava/lang/Object;", 3, 2, c)

    return cb.build()


def build_hash_map() -> bytes:
    """Minimal real bytecode java/util/HashMap using open addressing and String polynomial hash."""
    cb = ClassBuilder("java/util/HashMap")
    cb.add_field(ACC_PRIVATE, "keys", "[Ljava/lang/String;")
    cb.add_field(ACC_PRIVATE, "vals", "[Ljava/lang/Object;")
    cb.add_field(ACC_PRIVATE, "len", "I")

    # private static int hashKey(String s)
    # locals: 0=s, 1=h, 2=i, 3=n
    c = CodeBuilder(cb)
    c.iconst(0).op(OP_ISTORE_1)
    c.iconst(0).op(OP_ISTORE_2)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "length", "()I").op(OP_ISTORE_3)
    c.label("hloop")
    c.op(OP_ILOAD_2).op(OP_ILOAD_3).branch(OP_IF_ICMPGE, "hdone")
    c.op(OP_ILOAD_1).iconst(31).op(OP_IMUL)
    c.op(OP_ALOAD_0).op(OP_ILOAD_2).invokevirtual("java/lang/String", "charAt", "(I)C")
    c.op(OP_IADD).op(OP_ISTORE_1)
    c.iinc(2, 1)
    c.branch(OP_GOTO, "hloop")
    c.label("hdone")
    c.op(OP_ILOAD_1).ldc_int(0x7FFFFFFF).op(OP_IAND).op(OP_IRETURN)
    cb.add_method(ACC_PRIVATE | ACC_STATIC, "hashKey", "(Ljava/lang/String;)I", 4, 4, c)

    # <init>()V
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V")
    c.op(OP_ALOAD_0).iconst(8).anewarray("java/lang/String").putfield("java/util/HashMap", "keys", "[Ljava/lang/String;")
    c.op(OP_ALOAD_0).iconst(8).anewarray("java/lang/Object").putfield("java/util/HashMap", "vals", "[Ljava/lang/Object;")
    c.op(OP_ALOAD_0).iconst(0).putfield("java/util/HashMap", "len", "I")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "()V", 3, 1, c)

    # size()I
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "len", "I").op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC, "size", "()I", 1, 1, c)

    # put(Ljava/lang/String;Ljava/lang/Object;)Ljava/lang/Object;
    # locals: 0=this, 1=key, 2=val, 3=cap, 4=idx, 5=probe, 6=old
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_1).branch(OP_IFNONNULL, "key_ok")
    c.new("java/lang/NullPointerException").op(OP_DUP)
    c.invokespecial("java/lang/NullPointerException", "<init>", "()V").op(OP_ATHROW)
    c.label("key_ok")
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "keys", "[Ljava/lang/String;").op(OP_ARRAYLENGTH).op(OP_ISTORE_3)
    c.op(OP_ALOAD_1).invokestatic("java/util/HashMap", "hashKey", "(Ljava/lang/String;)I")
    c.op(OP_ILOAD_3).op(OP_IREM).u1(OP_ISTORE, 4)
    c.iconst(0).u1(OP_ISTORE, 5)
    c.label("ploop")
    c.u1(OP_ILOAD, 5).op(OP_ILOAD_3).branch(OP_IF_ICMPGE, "pfull")
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "keys", "[Ljava/lang/String;")
    c.u1(OP_ILOAD, 4).op(OP_AALOAD).branch(OP_IFNONNULL, "pslot_used")
    # empty slot: insert
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "keys", "[Ljava/lang/String;")
    c.u1(OP_ILOAD, 4).op(OP_ALOAD_1).op(OP_AASTORE)
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "vals", "[Ljava/lang/Object;")
    c.u1(OP_ILOAD, 4).op(OP_ALOAD_2).op(OP_AASTORE)
    c.op(OP_ALOAD_0).op(OP_ALOAD_0).getfield("java/util/HashMap", "len", "I").iconst(1).op(OP_IADD)
    c.putfield("java/util/HashMap", "len", "I")
    c.op(OP_ACONST_NULL).op(OP_ARETURN)
    c.label("pslot_used")
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "keys", "[Ljava/lang/String;")
    c.u1(OP_ILOAD, 4).op(OP_AALOAD)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "pnext")
    # replace existing
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "vals", "[Ljava/lang/Object;")
    c.u1(OP_ILOAD, 4).op(OP_AALOAD).u1(OP_ASTORE, 6)
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "vals", "[Ljava/lang/Object;")
    c.u1(OP_ILOAD, 4).op(OP_ALOAD_2).op(OP_AASTORE)
    c.u1(OP_ALOAD, 6).op(OP_ARETURN)
    c.label("pnext")
    c.u1(OP_ILOAD, 4).iconst(1).op(OP_IADD).op(OP_ILOAD_3).op(OP_IREM).u1(OP_ISTORE, 4)
    c.iinc(5, 1)
    c.branch(OP_GOTO, "ploop")
    c.label("pfull")
    c.new("java/lang/OutOfMemoryError").op(OP_DUP)
    c.invokespecial("java/lang/OutOfMemoryError", "<init>", "()V").op(OP_ATHROW)
    cb.add_method(ACC_PUBLIC, "put", "(Ljava/lang/String;Ljava/lang/Object;)Ljava/lang/Object;", 5, 7, c)

    # get(Ljava/lang/String;)Ljava/lang/Object;
    # locals: 0=this, 1=key, 2=cap, 3=idx, 4=probe
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_1).branch(OP_IFNONNULL, "gkey_ok")
    c.op(OP_ACONST_NULL).op(OP_ARETURN)
    c.label("gkey_ok")
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "keys", "[Ljava/lang/String;").op(OP_ARRAYLENGTH).op(OP_ISTORE_2)
    c.op(OP_ALOAD_1).invokestatic("java/util/HashMap", "hashKey", "(Ljava/lang/String;)I")
    c.op(OP_ILOAD_2).op(OP_IREM).op(OP_ISTORE_3)
    c.iconst(0).u1(OP_ISTORE, 4)
    c.label("gloop")
    c.u1(OP_ILOAD, 4).op(OP_ILOAD_2).branch(OP_IF_ICMPGE, "gmiss")
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "keys", "[Ljava/lang/String;")
    c.op(OP_ILOAD_3).op(OP_AALOAD).branch(OP_IFNONNULL, "gslot_used")
    c.op(OP_ACONST_NULL).op(OP_ARETURN)
    c.label("gslot_used")
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "keys", "[Ljava/lang/String;")
    c.op(OP_ILOAD_3).op(OP_AALOAD)
    c.op(OP_ALOAD_1).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "gnext")
    c.op(OP_ALOAD_0).getfield("java/util/HashMap", "vals", "[Ljava/lang/Object;")
    c.op(OP_ILOAD_3).op(OP_AALOAD).op(OP_ARETURN)
    c.label("gnext")
    c.op(OP_ILOAD_3).iconst(1).op(OP_IADD).op(OP_ILOAD_2).op(OP_IREM).op(OP_ISTORE_3)
    c.iinc(4, 1)
    c.branch(OP_GOTO, "gloop")
    c.label("gmiss")
    c.op(OP_ACONST_NULL).op(OP_ARETURN)
    cb.add_method(ACC_PUBLIC, "get", "(Ljava/lang/String;)Ljava/lang/Object;", 4, 5, c)

    return cb.build()


def build_cap_report_entry() -> bytes:
    """Data model class holding a Packages/1 asset entry with boxed Integer size."""
    cb = ClassBuilder("CapReportEntry")
    cb.add_field(ACC_PRIVATE, "name", "Ljava/lang/String;")
    cb.add_field(ACC_PRIVATE, "size", "Ljava/lang/Integer;")
    cb.add_field(ACC_PRIVATE, "content", "Ljava/lang/String;")

    # <init>(String name, Integer size, String content)
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokespecial("java/lang/Object", "<init>", "()V")
    c.op(OP_ALOAD_0).op(OP_ALOAD_1).putfield("CapReportEntry", "name", "Ljava/lang/String;")
    c.op(OP_ALOAD_0).op(OP_ALOAD_2).putfield("CapReportEntry", "size", "Ljava/lang/Integer;")
    c.op(OP_ALOAD_0).op(OP_ALOAD_3).putfield("CapReportEntry", "content", "Ljava/lang/String;")
    c.op(OP_RETURN)
    cb.add_method(ACC_PUBLIC, "<init>", "(Ljava/lang/String;Ljava/lang/Integer;Ljava/lang/String;)V", 2, 4, c)

    for fname, mname, desc in [
        ("name", "getName", "()Ljava/lang/String;"),
        ("size", "getSize", "()Ljava/lang/Integer;"),
        ("content", "getContent", "()Ljava/lang/String;"),
    ]:
        c = CodeBuilder(cb)
        c.op(OP_ALOAD_0).getfield("CapReportEntry", fname, desc[2:]).op(OP_ARETURN)
        cb.add_method(ACC_PUBLIC, mname, desc, 1, 1, c)

    return cb.build()


def build_cap_report_app() -> bytes:
    """Multi-class Java app fixture exercising Packages/1 + Collections + Comparable + rbt/cap/Vfs."""
    cb = ClassBuilder("CapReportApp")

    # Helper: emit try { action } catch (exc_cls) { set bit }
    def catch_exc_bit(c: CodeBuilder, exc_cls: str, bit: int, mask_slot: int, lbl: str, action) -> None:
        s_lbl = f"{lbl}_s"
        e_lbl = f"{lbl}_e"
        h_lbl = f"{lbl}_h"
        d_lbl = f"{lbl}_d"
        c.label(s_lbl)
        action(c)
        c.label(e_lbl)
        c.branch(OP_GOTO, d_lbl)
        c.label(h_lbl)
        c.op(OP_POP)
        c.u1(OP_ILOAD, mask_slot).iconst(bit).op(OP_IOR).u1(OP_ISTORE, mask_slot)
        c.label(d_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, exc_cls)

    # public static String bytesToString(byte[] buf, int len)
    # locals: 0=buf, 1=len, 2=sb, 3=i
    c = CodeBuilder(cb)
    c.new("java/lang/StringBuilder").op(OP_DUP)
    c.invokespecial("java/lang/StringBuilder", "<init>", "()V").op(OP_ASTORE_2)
    c.iconst(0).op(OP_ISTORE_3)
    c.label("b2s_loop")
    c.op(OP_ILOAD_3).op(OP_ILOAD_1).branch(OP_IF_ICMPGE, "b2s_done")
    c.op(OP_ALOAD_2)
    c.op(OP_ALOAD_0).op(OP_ILOAD_3).op(OP_BALOAD)
    c.ldc_int(0xFF).op(OP_IAND).op(OP_I2C)
    c.invokevirtual("java/lang/StringBuilder", "append", "(C)Ljava/lang/StringBuilder;").op(OP_POP)
    c.iinc(3, 1)
    c.branch(OP_GOTO, "b2s_loop")
    c.label("b2s_done")
    c.op(OP_ALOAD_2).invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").op(OP_ARETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "bytesToString", "([BI)Ljava/lang/String;", 4, 4, c)

    # public static byte[] stringToBytes(String s)
    # locals: 0=s, 1=n, 2=arr, 3=i
    c = CodeBuilder(cb)
    c.op(OP_ALOAD_0).invokevirtual("java/lang/String", "length", "()I").op(OP_ISTORE_1)
    c.op(OP_ILOAD_1).u1(OP_NEWARRAY, T_BYTE).op(OP_ASTORE_2)
    c.iconst(0).op(OP_ISTORE_3)
    c.label("s2b_loop")
    c.op(OP_ILOAD_3).op(OP_ILOAD_1).branch(OP_IF_ICMPGE, "s2b_done")
    c.op(OP_ALOAD_2).op(OP_ILOAD_3)
    c.op(OP_ALOAD_0).op(OP_ILOAD_3).invokevirtual("java/lang/String", "charAt", "(I)C").op(OP_I2B)
    c.op(OP_BASTORE)
    c.iinc(3, 1)
    c.branch(OP_GOTO, "s2b_loop")
    c.label("s2b_done")
    c.op(OP_ALOAD_2).op(OP_ARETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "stringToBytes", "(Ljava/lang/String;)[B", 4, 4, c)

    # public static CapReportEntry readPkgAsset(long hi, long lo, String name)
    # locals: 0=hi(2), 2=lo(2), 4=name, 5=handle(2), 7=sz(2), 9=buf, 10=nread, 11=text
    c = CodeBuilder(cb)
    c.op(OP_LLOAD_0).op(OP_LLOAD_2)
    c.invokestatic("rbt/cap/Pkg", "openAsset", "(JJ)J").u1(OP_LSTORE, 5)
    c.u1(OP_LLOAD, 5).op(OP_LCONST_0).op(OP_LCMP).branch(OP_IFGT, "pkg_ok")
    c.op(OP_ACONST_NULL).op(OP_ARETURN)
    c.label("pkg_ok")
    c.invokestatic("rbt/cap/Pkg", "lastAssetSize", "()J").u1(OP_LSTORE, 7)
    c.u1(OP_LLOAD, 7).op(OP_L2I).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 9)
    c.u1(OP_LLOAD, 5).op(OP_LCONST_0).u1(OP_ALOAD, 9)
    c.invokestatic("rbt/cap/Pkg", "readAsset", "(JJ[B)I").u1(OP_ISTORE, 10)
    c.u1(OP_LLOAD, 5).invokestatic("rbt/cap/Pkg", "closeAsset", "(J)I").op(OP_POP)
    c.u1(OP_ALOAD, 9).u1(OP_ILOAD, 10)
    c.invokestatic("CapReportApp", "bytesToString", "([BI)Ljava/lang/String;").u1(OP_ASTORE, 11)
    c.new("CapReportEntry").op(OP_DUP)
    c.u1(OP_ALOAD, 4)
    c.u1(OP_LLOAD, 7).op(OP_L2I).invokestatic("java/lang/Integer", "valueOf", "(I)Ljava/lang/Integer;")
    c.u1(OP_ALOAD, 11)
    c.invokespecial("CapReportEntry", "<init>", "(Ljava/lang/String;Ljava/lang/Integer;Ljava/lang/String;)V")
    c.op(OP_ARETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "readPkgAsset", "(JJLjava/lang/String;)LCapReportEntry;", 6, 12, c)

    # public static int run()
    # locals:
    #   0=hello(CapReportEntry), 1=cfg(CapReportEntry), 2=list(ArrayList), 3=map(HashMap)
    #   4=cmp(I), 5=sb(StringBuilder), 6=report(String), 7=rbytes(byte[])
    #   8=rlen(I), 9=fd(long: 9,10), 11=st(long[]), 12=entries(String[])
    #   13=idx(I), 14=found(I), 15=readbuf(byte[]), 16=nread(I), 17=esc_mask(I), 18=tmpStr
    c = CodeBuilder(cb)

    # 1. Read hello.txt + config.txt from Packages/1
    c.ldc_long(0xF694CE8DD5ED3057).ldc_long(0x69B458AD8C5C2657).ldc_str("hello.txt")
    c.invokestatic("CapReportApp", "readPkgAsset", "(JJLjava/lang/String;)LCapReportEntry;").op(OP_ASTORE_0)
    c.op(OP_ALOAD_0).branch(OP_IFNONNULL, "h_nn")
    c.iconst(-1).op(OP_IRETURN)
    c.label("h_nn")
    c.op(OP_ALOAD_0).invokevirtual("CapReportEntry", "getContent", "()Ljava/lang/String;")
    c.ldc_str("from-packages-1").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "h_eq")
    c.iconst(-2).op(OP_IRETURN)
    c.label("h_eq")

    c.ldc_long(0xFB7E1B4715060B78).ldc_long(0xBAF03003C07846C4).ldc_str("config.txt")
    c.invokestatic("CapReportApp", "readPkgAsset", "(JJLjava/lang/String;)LCapReportEntry;").op(OP_ASTORE_1)
    c.op(OP_ALOAD_1).branch(OP_IFNONNULL, "c_nn")
    c.iconst(-3).op(OP_IRETURN)
    c.label("c_nn")
    c.op(OP_ALOAD_1).invokevirtual("CapReportEntry", "getContent", "()Ljava/lang/String;")
    c.ldc_str("rbt-pal-w2-config").invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "c_eq")
    c.iconst(-4).op(OP_IRETURN)
    c.label("c_eq")

    # 2. Populate ArrayList & HashMap
    c.new("java/util/ArrayList").op(OP_DUP).invokespecial("java/util/ArrayList", "<init>", "()V").op(OP_ASTORE_2)
    c.op(OP_ALOAD_2).op(OP_ALOAD_0).invokevirtual("java/util/ArrayList", "add", "(Ljava/lang/Object;)Z").op(OP_POP)
    c.op(OP_ALOAD_2).op(OP_ALOAD_1).invokevirtual("java/util/ArrayList", "add", "(Ljava/lang/Object;)Z").op(OP_POP)
    c.op(OP_ALOAD_2).invokevirtual("java/util/ArrayList", "size", "()I").iconst(2).branch(OP_IF_ICMPEQ, "list_ok")
    c.iconst(-5).op(OP_IRETURN)
    c.label("list_ok")

    c.new("java/util/HashMap").op(OP_DUP).invokespecial("java/util/HashMap", "<init>", "()V").op(OP_ASTORE_3)
    c.op(OP_ALOAD_3).op(OP_ALOAD_0).invokevirtual("CapReportEntry", "getName", "()Ljava/lang/String;").op(OP_ALOAD_0)
    c.invokevirtual("java/util/HashMap", "put", "(Ljava/lang/String;Ljava/lang/Object;)Ljava/lang/Object;").op(OP_POP)
    c.op(OP_ALOAD_3).op(OP_ALOAD_1).invokevirtual("CapReportEntry", "getName", "()Ljava/lang/String;").op(OP_ALOAD_1)
    c.invokevirtual("java/util/HashMap", "put", "(Ljava/lang/String;Ljava/lang/Object;)Ljava/lang/Object;").op(OP_POP)
    c.op(OP_ALOAD_3).invokevirtual("java/util/HashMap", "size", "()I").iconst(2).branch(OP_IF_ICMPEQ, "map_sz_ok")
    c.iconst(-6).op(OP_IRETURN)
    c.label("map_sz_ok")
    c.op(OP_ALOAD_3).ldc_str("hello.txt").invokevirtual("java/util/HashMap", "get", "(Ljava/lang/String;)Ljava/lang/Object;")
    c.op(OP_ALOAD_0).branch(OP_IF_ACMPEQ, "map_g1_ok")
    c.iconst(-7).op(OP_IRETURN)
    c.label("map_g1_ok")
    c.op(OP_ALOAD_3).ldc_str("config.txt").invokevirtual("java/util/HashMap", "get", "(Ljava/lang/String;)Ljava/lang/Object;")
    c.op(OP_ALOAD_1).branch(OP_IF_ACMPEQ, "map_g2_ok")
    c.iconst(-8).op(OP_IRETURN)
    c.label("map_g2_ok")

    # 3. Compare boxed Integer sizes via Comparable.compareTo(Object)
    # (list.get(0)).getSize().compareTo((list.get(1)).getSize()) < 0
    c.op(OP_ALOAD_2).iconst(0).invokevirtual("java/util/ArrayList", "get", "(I)Ljava/lang/Object;")
    c.checkcast("CapReportEntry").invokevirtual("CapReportEntry", "getSize", "()Ljava/lang/Integer;")
    c.op(OP_ALOAD_2).iconst(1).invokevirtual("java/util/ArrayList", "get", "(I)Ljava/lang/Object;")
    c.checkcast("CapReportEntry").invokevirtual("CapReportEntry", "getSize", "()Ljava/lang/Integer;")
    c.invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I")
    c.u1(OP_ISTORE, 4)
    c.u1(OP_ILOAD, 4).branch(OP_IFLT, "cmp1_ok")
    c.iconst(-9).op(OP_IRETURN)
    c.label("cmp1_ok")

    c.op(OP_ALOAD_1).invokevirtual("CapReportEntry", "getSize", "()Ljava/lang/Integer;")
    c.op(OP_ALOAD_0).invokevirtual("CapReportEntry", "getSize", "()Ljava/lang/Integer;")
    c.invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I")
    c.branch(OP_IFGT, "cmp2_ok")
    c.iconst(-10).op(OP_IRETURN)
    c.label("cmp2_ok")

    c.op(OP_ALOAD_0).invokevirtual("CapReportEntry", "getSize", "()Ljava/lang/Integer;")
    c.op(OP_ALOAD_0).invokevirtual("CapReportEntry", "getSize", "()Ljava/lang/Integer;")
    c.invokeinterface("java/lang/Comparable", "compareTo", "(Ljava/lang/Object;)I")
    c.branch(OP_IFEQ, "cmp3_ok")
    c.iconst(-11).op(OP_IRETURN)
    c.label("cmp3_ok")

    # 4. Build report string via StringBuilder
    c.new("java/lang/StringBuilder").op(OP_DUP).invokespecial("java/lang/StringBuilder", "<init>", "()V").u1(OP_ASTORE, 5)
    c.u1(OP_ALOAD, 5)
    c.ldc_str("hello=").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).invokevirtual("CapReportEntry", "getContent", "()Ljava/lang/String;")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.ldc_str("(").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_0).invokevirtual("CapReportEntry", "getSize", "()Ljava/lang/Integer;")
    c.invokevirtual("java/lang/Integer", "intValue", "()I")
    c.invokevirtual("java/lang/StringBuilder", "append", "(I)Ljava/lang/StringBuilder;")
    c.ldc_str(");config=").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_1).invokevirtual("CapReportEntry", "getContent", "()Ljava/lang/String;")
    c.invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.ldc_str("(").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.op(OP_ALOAD_1).invokevirtual("CapReportEntry", "getSize", "()Ljava/lang/Integer;")
    c.invokevirtual("java/lang/Integer", "intValue", "()I")
    c.invokevirtual("java/lang/StringBuilder", "append", "(I)Ljava/lang/StringBuilder;")
    c.ldc_str(");cmp=").invokevirtual("java/lang/StringBuilder", "append", "(Ljava/lang/String;)Ljava/lang/StringBuilder;")
    c.u1(OP_ILOAD, 4).invokevirtual("java/lang/StringBuilder", "append", "(I)Ljava/lang/StringBuilder;")
    c.invokevirtual("java/lang/StringBuilder", "toString", "()Ljava/lang/String;").u1(OP_ASTORE, 6)

    c.u1(OP_ALOAD, 6).ldc_str("hello=from-packages-1(15);config=rbt-pal-w2-config(17);cmp=-1")
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "rep_ok")
    c.iconst(-12).op(OP_IRETURN)
    c.label("rep_ok")

    c.u1(OP_ALOAD, 6).invokestatic("CapReportApp", "stringToBytes", "(Ljava/lang/String;)[B").u1(OP_ASTORE, 7)
    c.u1(OP_ALOAD, 7).op(OP_ARRAYLENGTH).u1(OP_ISTORE, 8)

    # 5. Vfs.mkdir("reports")
    c.ldc_str("reports").invokestatic("rbt/cap/Vfs", "mkdir", "(Ljava/lang/String;)I")
    c.branch(OP_IFEQ, "mk_ok")
    c.iconst(-13).op(OP_IRETURN)
    c.label("mk_ok")

    # 6. Open "reports/draft.txt" RW (3), write report, close
    c.ldc_str("reports/draft.txt").iconst(3).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").u1(OP_LSTORE, 9)
    c.u1(OP_LLOAD, 9).op(OP_LCONST_0).u1(OP_ALOAD, 7).u1(OP_ILOAD, 8)
    c.invokestatic("rbt/cap/Vfs", "write", "(JJ[BI)I")
    c.u1(OP_ILOAD, 8).branch(OP_IF_ICMPEQ, "wr_ok")
    c.iconst(-14).op(OP_IRETURN)
    c.label("wr_ok")
    c.u1(OP_LLOAD, 9).invokestatic("rbt/cap/Vfs", "close", "(J)I")
    c.branch(OP_IFEQ, "cl1_ok")
    c.iconst(-15).op(OP_IRETURN)
    c.label("cl1_ok")

    # 7. Stat "reports/draft.txt"
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).u1(OP_ASTORE, 11)
    c.ldc_str("reports/draft.txt").u1(OP_ALOAD, 11).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I")
    c.branch(OP_IFEQ, "st1_ok")
    c.iconst(-16).op(OP_IRETURN)
    c.label("st1_ok")
    c.u1(OP_ALOAD, 11).iconst(0).op(OP_LALOAD).op(OP_LCONST_0).op(OP_LCMP).branch(OP_IFEQ, "st1_file")
    c.iconst(-17).op(OP_IRETURN)
    c.label("st1_file")
    c.u1(OP_ALOAD, 11).iconst(1).op(OP_LALOAD).u1(OP_ILOAD, 8).op(OP_I2L).op(OP_LCMP).branch(OP_IFEQ, "st1_sz")
    c.iconst(-18).op(OP_IRETURN)
    c.label("st1_sz")

    # 8. List "reports" and verify "draft.txt" is present
    c.ldc_str("reports").invokestatic("rbt/cap/Vfs", "list", "(Ljava/lang/String;)[Ljava/lang/String;").u1(OP_ASTORE, 12)
    c.iconst(0).u1(OP_ISTORE, 13)
    c.iconst(0).u1(OP_ISTORE, 14)
    c.label("ls_loop")
    c.u1(OP_ILOAD, 13).u1(OP_ALOAD, 12).op(OP_ARRAYLENGTH).branch(OP_IF_ICMPGE, "ls_done")
    c.u1(OP_ALOAD, 12).u1(OP_ILOAD, 13).op(OP_AALOAD).ldc_str("draft.txt")
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFEQ, "ls_next")
    c.iconst(1).u1(OP_ISTORE, 14)
    c.label("ls_next")
    c.iinc(13, 1)
    c.branch(OP_GOTO, "ls_loop")
    c.label("ls_done")
    c.u1(OP_ILOAD, 14).iconst(1).branch(OP_IF_ICMPEQ, "ls_ok")
    c.iconst(-19).op(OP_IRETURN)
    c.label("ls_ok")

    # 9. Rename "reports/draft.txt" -> "reports/final.txt", verify old missing and new matches
    c.ldc_str("reports/draft.txt").ldc_str("reports/final.txt")
    c.invokestatic("rbt/cap/Vfs", "rename", "(Ljava/lang/String;Ljava/lang/String;)I")
    c.branch(OP_IFEQ, "rn_ok")
    c.iconst(-20).op(OP_IRETURN)
    c.label("rn_ok")
    c.ldc_str("reports/draft.txt").u1(OP_ALOAD, 11).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I")
    c.iconst(-1).branch(OP_IF_ICMPEQ, "st_old_gone")
    c.iconst(-21).op(OP_IRETURN)
    c.label("st_old_gone")
    c.ldc_str("reports/final.txt").u1(OP_ALOAD, 11).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I")
    c.branch(OP_IFEQ, "st2_ok")
    c.iconst(-22).op(OP_IRETURN)
    c.label("st2_ok")
    c.u1(OP_ALOAD, 11).iconst(1).op(OP_LALOAD).u1(OP_ILOAD, 8).op(OP_I2L).op(OP_LCMP).branch(OP_IFEQ, "st2_sz")
    c.iconst(-23).op(OP_IRETURN)
    c.label("st2_sz")

    # 10. Open "reports/final.txt" RW (3), read back & verify exact content
    c.ldc_str("reports/final.txt").iconst(3).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").u1(OP_LSTORE, 9)
    c.u1(OP_ILOAD, 8).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 15)
    c.u1(OP_LLOAD, 9).op(OP_LCONST_0).u1(OP_ALOAD, 15)
    c.invokestatic("rbt/cap/Vfs", "read", "(JJ[B)I").u1(OP_ISTORE, 16)
    c.u1(OP_ILOAD, 16).u1(OP_ILOAD, 8).branch(OP_IF_ICMPEQ, "rd1_len")
    c.iconst(-24).op(OP_IRETURN)
    c.label("rd1_len")
    c.u1(OP_ALOAD, 15).u1(OP_ILOAD, 16).invokestatic("CapReportApp", "bytesToString", "([BI)Ljava/lang/String;")
    c.u1(OP_ALOAD, 6).invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "rd1_eq")
    c.iconst(-25).op(OP_IRETURN)
    c.label("rd1_eq")

    # 11. Truncate to 16 bytes, close, stat == 16, reopen RO (1), read 16 + EOF at 16, close
    c.u1(OP_LLOAD, 9).ldc_long(16).invokestatic("rbt/cap/Vfs", "truncate", "(JJ)I")
    c.branch(OP_IFEQ, "tr_ok")
    c.iconst(-26).op(OP_IRETURN)
    c.label("tr_ok")
    c.u1(OP_LLOAD, 9).invokestatic("rbt/cap/Vfs", "close", "(J)I")
    c.branch(OP_IFEQ, "cl2_ok")
    c.iconst(-27).op(OP_IRETURN)
    c.label("cl2_ok")

    c.ldc_str("reports/final.txt").u1(OP_ALOAD, 11).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I")
    c.branch(OP_IFEQ, "st3_ok")
    c.iconst(-28).op(OP_IRETURN)
    c.label("st3_ok")
    c.u1(OP_ALOAD, 11).iconst(1).op(OP_LALOAD).ldc_long(16).op(OP_LCMP).branch(OP_IFEQ, "st3_sz")
    c.iconst(-29).op(OP_IRETURN)
    c.label("st3_sz")

    c.ldc_str("reports/final.txt").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").u1(OP_LSTORE, 9)
    c.iconst(32).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 15)
    c.u1(OP_LLOAD, 9).op(OP_LCONST_0).u1(OP_ALOAD, 15)
    c.invokestatic("rbt/cap/Vfs", "read", "(JJ[B)I").u1(OP_ISTORE, 16)
    c.u1(OP_ILOAD, 16).iconst(16).branch(OP_IF_ICMPEQ, "rd2_len")
    c.iconst(-30).op(OP_IRETURN)
    c.label("rd2_len")
    c.u1(OP_ALOAD, 15).u1(OP_ILOAD, 16).invokestatic("CapReportApp", "bytesToString", "([BI)Ljava/lang/String;")
    c.u1(OP_ALOAD, 6).iconst(0).iconst(16).invokevirtual("java/lang/String", "substring", "(II)Ljava/lang/String;")
    c.invokevirtual("java/lang/String", "equals", "(Ljava/lang/Object;)Z")
    c.branch(OP_IFNE, "rd2_eq")
    c.iconst(-31).op(OP_IRETURN)
    c.label("rd2_eq")
    # EOF read at offset 16 must yield 0
    c.u1(OP_LLOAD, 9).ldc_long(16).u1(OP_ALOAD, 15)
    c.invokestatic("rbt/cap/Vfs", "read", "(JJ[B)I")
    c.branch(OP_IFEQ, "rd2_eof")
    c.iconst(-32).op(OP_IRETURN)
    c.label("rd2_eof")
    c.u1(OP_LLOAD, 9).invokestatic("rbt/cap/Vfs", "close", "(J)I")
    c.branch(OP_IFEQ, "cl3_ok")
    c.iconst(-33).op(OP_IRETURN)
    c.label("cl3_ok")

    # 12. Verify traversal escape ("../escape") rejected with SecurityException across all path ops
    c.iconst(0).u1(OP_ISTORE, 17)
    catch_exc_bit(c, "java/lang/SecurityException", 1, 17, "esc_open",
                  lambda c=c: c.ldc_str("../escape").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    catch_exc_bit(c, "java/lang/SecurityException", 2, 17, "esc_stat",
                  lambda c=c: c.ldc_str("../escape").u1(OP_ALOAD, 11).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 4, 17, "esc_mkdir",
                  lambda c=c: c.ldc_str("../escape").invokestatic("rbt/cap/Vfs", "mkdir", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 8, 17, "esc_list",
                  lambda c=c: c.ldc_str("../escape").invokestatic("rbt/cap/Vfs", "list", "(Ljava/lang/String;)[Ljava/lang/String;").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 16, 17, "esc_rn1",
                  lambda c=c: c.ldc_str("../escape").ldc_str("ok.txt").invokestatic("rbt/cap/Vfs", "rename", "(Ljava/lang/String;Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 32, 17, "esc_rn2",
                  lambda c=c: c.ldc_str("reports/final.txt").ldc_str("../escape").invokestatic("rbt/cap/Vfs", "rename", "(Ljava/lang/String;Ljava/lang/String;)I").op(OP_POP))
    c.u1(OP_ILOAD, 17).iconst(63).branch(OP_IF_ICMPEQ, "esc_all_ok")
    c.iconst(-34).op(OP_IRETURN)
    c.label("esc_all_ok")

    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "run", "()I", 6, 19, c)

    # public static int capDeniedTest() -> returns bitmask 511 when all 9 Vfs natives throw SecurityException
    c = CodeBuilder(cb)
    c.iconst(0).u1(OP_ISTORE, 0)
    c.iconst(4).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 1)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).u1(OP_ASTORE, 2)
    catch_exc_bit(c, "java/lang/SecurityException", 1, 0, "cd_open",
                  lambda c=c: c.ldc_str("a.txt").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    catch_exc_bit(c, "java/lang/SecurityException", 2, 0, "cd_read",
                  lambda c=c: c.op(OP_LCONST_1).op(OP_LCONST_0).op(OP_ALOAD_1).invokestatic("rbt/cap/Vfs", "read", "(JJ[B)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 4, 0, "cd_write",
                  lambda c=c: c.op(OP_LCONST_1).op(OP_LCONST_0).op(OP_ALOAD_1).iconst(4).invokestatic("rbt/cap/Vfs", "write", "(JJ[BI)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 8, 0, "cd_stat",
                  lambda c=c: c.ldc_str("a.txt").op(OP_ALOAD_2).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 16, 0, "cd_mkdir",
                  lambda c=c: c.ldc_str("dir").invokestatic("rbt/cap/Vfs", "mkdir", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 32, 0, "cd_list",
                  lambda c=c: c.ldc_str("").invokestatic("rbt/cap/Vfs", "list", "(Ljava/lang/String;)[Ljava/lang/String;").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 64, 0, "cd_rename",
                  lambda c=c: c.ldc_str("a.txt").ldc_str("b.txt").invokestatic("rbt/cap/Vfs", "rename", "(Ljava/lang/String;Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 128, 0, "cd_trunc",
                  lambda c=c: c.op(OP_LCONST_1).op(OP_LCONST_0).invokestatic("rbt/cap/Vfs", "truncate", "(JJ)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 256, 0, "cd_close",
                  lambda c=c: c.op(OP_LCONST_1).invokestatic("rbt/cap/Vfs", "close", "(J)I").op(OP_POP))
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "capDeniedTest", "()I", 6, 3, c)

    # public static int vfsErrorsTest() -> tests bad paths, bad rights, write quota, double close, RO write
    c = CodeBuilder(cb)
    c.iconst(0).u1(OP_ISTORE, 0)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).u1(OP_ASTORE, 1)
    # 1: absolute path "/abs" -> SecurityException
    catch_exc_bit(c, "java/lang/SecurityException", 1, 0, "ve_abs",
                  lambda c=c: c.ldc_str("/abs").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    # 2: nested traversal "a/../b" -> SecurityException
    catch_exc_bit(c, "java/lang/SecurityException", 2, 0, "ve_trav",
                  lambda c=c: c.ldc_str("a/../b").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    # 4: dot segment "a/./b" -> IllegalArgumentException
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 4, 0, "ve_dot",
                  lambda c=c: c.ldc_str("a/./b").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    # 8: empty path for open -> IllegalArgumentException
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 8, 0, "ve_empty",
                  lambda c=c: c.ldc_str("").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    # 16: invalid rights 0 -> IllegalArgumentException
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 16, 0, "ve_r0",
                  lambda c=c: c.ldc_str("ok.txt").iconst(0).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    # 32: invalid rights 4 -> IllegalArgumentException
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 32, 0, "ve_r4",
                  lambda c=c: c.ldc_str("ok.txt").iconst(4).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    # 64: backslash "a\\b" -> IllegalArgumentException
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 64, 0, "ve_bslash",
                  lambda c=c: c.ldc_str("a\\b").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    # 128: trailing slash "a/" -> IllegalArgumentException
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 128, 0, "ve_tslash",
                  lambda c=c: c.ldc_str("a/").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    # 256: write quota exceeded via large truncate -> OutOfMemoryError
    c.ldc_str("q.txt").iconst(3).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").u1(OP_LSTORE, 2)
    catch_exc_bit(c, "java/lang/OutOfMemoryError", 256, 0, "ve_qtrunc",
                  lambda c=c: c.u1(OP_LLOAD, 2).ldc_long(100000).invokestatic("rbt/cap/Vfs", "truncate", "(JJ)I").op(OP_POP))
    c.u1(OP_LLOAD, 2).invokestatic("rbt/cap/Vfs", "close", "(J)I").op(OP_POP)
    # 512: double close -> IllegalArgumentException
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 512, 0, "ve_dclose",
                  lambda c=c: c.u1(OP_LLOAD, 2).invokestatic("rbt/cap/Vfs", "close", "(J)I").op(OP_POP))
    # 1024: write on RO fd -> SecurityException
    c.ldc_str("q.txt").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").u1(OP_LSTORE, 2)
    c.iconst(4).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 4)
    catch_exc_bit(c, "java/lang/SecurityException", 1024, 0, "ve_rowr",
                  lambda c=c: c.u1(OP_LLOAD, 2).op(OP_LCONST_0).u1(OP_ALOAD, 4).iconst(4).invokestatic("rbt/cap/Vfs", "write", "(JJ[BI)I").op(OP_POP))
    c.u1(OP_LLOAD, 2).invokestatic("rbt/cap/Vfs", "close", "(J)I").op(OP_POP)
    # 2048: unknown Vfs method -> SecurityException
    catch_exc_bit(c, "java/lang/SecurityException", 2048, 0, "ve_unk",
                  lambda c=c: c.ldc_str("q.txt").iconst(1).invokestatic("rbt/cap/Vfs", "chmod", "(Ljava/lang/String;I)I").op(OP_POP))
    c.op(OP_ILOAD_0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "vfsErrorsTest", "()I", 6, 5, c)

    return cb.build()


def build_cap_report_bad_ops() -> bytes:
    """Negative test class calling quota-exceeding write and unknown rbt/cap/Vfs method."""
    cb = ClassBuilder("CapReportBadOps")

    c = CodeBuilder(cb)
    c.ldc_str("q.txt").iconst(1).invokestatic("rbt/cap/Vfs", "chmod", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownVfsMethod", "()V", 2, 0, c)

    return cb.build()


def build_wave33_test() -> bytes:
    """Wave 33 tests: capability-scoped rbt/cap/Log and rbt/cap/Vfs.{unlink,revoke}."""
    cb = ClassBuilder("Wave33Test")

    def catch_exc_bit(c: CodeBuilder, exc_cls: str, bit: int, mask_slot: int, lbl: str, action) -> None:
        s_lbl = f"{lbl}_s"
        e_lbl = f"{lbl}_e"
        h_lbl = f"{lbl}_h"
        d_lbl = f"{lbl}_d"
        c.label(s_lbl)
        action(c)
        c.label(e_lbl)
        c.branch(OP_GOTO, d_lbl)
        c.label(h_lbl)
        c.op(OP_POP)
        c.u1(OP_ILOAD, mask_slot).iconst(bit).op(OP_IOR).u1(OP_ISTORE, mask_slot)
        c.label(d_lbl)
        c.catch(s_lbl, e_lbl, h_lbl, exc_cls)

    # public static int logWriteTest() -> returns 1 if all Log.write & boundary checks pass
    c = CodeBuilder(cb)
    c.ldc_str("[JVM] hello").invokestatic("rbt/cap/Log", "write", "(Ljava/lang/String;)I")
    c.iconst(11).branch(OP_IF_ICMPEQ, "lw_s1")
    c.iconst(-1).op(OP_IRETURN)
    c.label("lw_s1")
    c.ldc_str("").invokestatic("rbt/cap/Log", "write", "(Ljava/lang/String;)I")
    c.branch(OP_IFEQ, "lw_s2")
    c.iconst(-2).op(OP_IRETURN)
    c.label("lw_s2")
    # byte[] {'!', '\n', 'X'}, write first 2 bytes then 0 bytes
    c.iconst(3).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 0)
    c.u1(OP_ALOAD, 0).iconst(0).iconst(33).op(OP_BASTORE)
    c.u1(OP_ALOAD, 0).iconst(1).iconst(10).op(OP_BASTORE)
    c.u1(OP_ALOAD, 0).iconst(2).iconst(88).op(OP_BASTORE)
    c.u1(OP_ALOAD, 0).iconst(2).invokestatic("rbt/cap/Log", "write", "([BI)I")
    c.iconst(2).branch(OP_IF_ICMPEQ, "lw_b1")
    c.iconst(-3).op(OP_IRETURN)
    c.label("lw_b1")
    c.u1(OP_ALOAD, 0).iconst(0).invokestatic("rbt/cap/Log", "write", "([BI)I")
    c.branch(OP_IFEQ, "lw_b2")
    c.iconst(-4).op(OP_IRETURN)
    c.label("lw_b2")
    # Empty 0-byte array write
    c.iconst(0).u1(OP_NEWARRAY, T_BYTE).iconst(0).invokestatic("rbt/cap/Log", "write", "([BI)I")
    c.branch(OP_IFEQ, "lw_b3")
    c.iconst(-5).op(OP_IRETURN)
    c.label("lw_b3")
    # Error matrix (bits 1..32 -> 63)
    c.iconst(0).u1(OP_ISTORE, 1)
    catch_exc_bit(c, "java/lang/NullPointerException", 1, 1, "lw_ns",
                  lambda c=c: c.op(OP_ACONST_NULL).invokestatic("rbt/cap/Log", "write", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/NullPointerException", 2, 1, "lw_nb",
                  lambda c=c: c.op(OP_ACONST_NULL).iconst(0).invokestatic("rbt/cap/Log", "write", "([BI)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/ArrayIndexOutOfBoundsException", 4, 1, "lw_neg",
                  lambda c=c: c.u1(OP_ALOAD, 0).iconst(-1).invokestatic("rbt/cap/Log", "write", "([BI)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/ArrayIndexOutOfBoundsException", 8, 1, "lw_oob",
                  lambda c=c: c.u1(OP_ALOAD, 0).iconst(4).invokestatic("rbt/cap/Log", "write", "([BI)I").op(OP_POP))
    # 257-byte byte[] -> IllegalArgumentException (exceeds JVM_LOG_MAX_LEN = 256)
    c.iconst(257).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 2)
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 16, 1, "lw_bigb",
                  lambda c=c: c.u1(OP_ALOAD, 2).iconst(257).invokestatic("rbt/cap/Log", "write", "([BI)I").op(OP_POP))
    # 257-byte String -> IllegalArgumentException
    c.ldc_str("a" * 257).u1(OP_ASTORE, 3)
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 32, 1, "lw_bigs",
                  lambda c=c: c.u1(OP_ALOAD, 3).invokestatic("rbt/cap/Log", "write", "(Ljava/lang/String;)I").op(OP_POP))
    c.u1(OP_ILOAD, 1).iconst(63).branch(OP_IF_ICMPEQ, "lw_errs_ok")
    c.iconst(-6).op(OP_IRETURN)
    c.label("lw_errs_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "logWriteTest", "()I", 4, 4, c)

    # public static int vfsUnlinkTest() -> returns 1 if create/unlink/stat/error checks pass
    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).u1(OP_ASTORE, 0)
    c.ldc_str("w33_del.txt").iconst(3).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J")
    c.u1(OP_LSTORE, 1)
    c.u1(OP_LLOAD, 1).invokestatic("rbt/cap/Vfs", "close", "(J)I").op(OP_POP)
    c.ldc_str("w33_del.txt").u1(OP_ALOAD, 0).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I")
    c.branch(OP_IFEQ, "vu_st1")
    c.iconst(-1).op(OP_IRETURN)
    c.label("vu_st1")
    c.ldc_str("w33_del.txt").invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I")
    c.branch(OP_IFEQ, "vu_ul1")
    c.iconst(-2).op(OP_IRETURN)
    c.label("vu_ul1")
    c.ldc_str("w33_del.txt").u1(OP_ALOAD, 0).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I")
    c.iconst(-1).branch(OP_IF_ICMPEQ, "vu_st2")
    c.iconst(-3).op(OP_IRETURN)
    c.label("vu_st2")
    c.iconst(0).u1(OP_ISTORE, 3)
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 1, 3, "vu_dup",
                  lambda c=c: c.ldc_str("w33_del.txt").invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 2, 3, "vu_trav",
                  lambda c=c: c.ldc_str("../escape").invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 4, 3, "vu_abs",
                  lambda c=c: c.ldc_str("/abs").invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/IllegalArgumentException", 8, 3, "vu_emp",
                  lambda c=c: c.ldc_str("").invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/NullPointerException", 16, 3, "vu_null",
                  lambda c=c: c.op(OP_ACONST_NULL).invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I").op(OP_POP))
    c.u1(OP_ILOAD, 3).iconst(31).branch(OP_IF_ICMPEQ, "vu_ok")
    c.iconst(-4).op(OP_IRETURN)
    c.label("vu_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "vfsUnlinkTest", "()I", 4, 4, c)

    # public static int vfsRevokeTest() -> revokes Vfs cap and returns 127 when all 7 follow-up ops throw SecurityException
    c = CodeBuilder(cb)
    c.invokestatic("rbt/cap/Vfs", "revoke", "()I")
    c.branch(OP_IFEQ, "vr_ok0")
    c.iconst(-1).op(OP_IRETURN)
    c.label("vr_ok0")
    c.iconst(0).u1(OP_ISTORE, 0)
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).u1(OP_ASTORE, 1)
    catch_exc_bit(c, "java/lang/SecurityException", 1, 0, "vr_open",
                  lambda c=c: c.ldc_str("x.txt").iconst(1).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").op(OP_POP2))
    catch_exc_bit(c, "java/lang/SecurityException", 2, 0, "vr_stat",
                  lambda c=c: c.ldc_str("x.txt").u1(OP_ALOAD, 1).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 4, 0, "vr_mkdir",
                  lambda c=c: c.ldc_str("d").invokestatic("rbt/cap/Vfs", "mkdir", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 8, 0, "vr_list",
                  lambda c=c: c.ldc_str("").invokestatic("rbt/cap/Vfs", "list", "(Ljava/lang/String;)[Ljava/lang/String;").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 16, 0, "vr_ren",
                  lambda c=c: c.ldc_str("a").ldc_str("b").invokestatic("rbt/cap/Vfs", "rename", "(Ljava/lang/String;Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 32, 0, "vr_unl",
                  lambda c=c: c.ldc_str("x.txt").invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 64, 0, "vr_rev2",
                  lambda c=c: c.invokestatic("rbt/cap/Vfs", "revoke", "()I").op(OP_POP))
    c.u1(OP_ILOAD, 0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "vfsRevokeTest", "()I", 4, 2, c)

    # public static int capDeniedTest() -> returns 15 when Log.write(String), Log.write([BI), Vfs.unlink, Vfs.revoke throw SecurityException
    c = CodeBuilder(cb)
    c.iconst(0).u1(OP_ISTORE, 0)
    c.iconst(4).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 1)
    catch_exc_bit(c, "java/lang/SecurityException", 1, 0, "w33cd_ls",
                  lambda c=c: c.ldc_str("hi").invokestatic("rbt/cap/Log", "write", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 2, 0, "w33cd_lb",
                  lambda c=c: c.u1(OP_ALOAD, 1).iconst(2).invokestatic("rbt/cap/Log", "write", "([BI)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 4, 0, "w33cd_un",
                  lambda c=c: c.ldc_str("x.txt").invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I").op(OP_POP))
    catch_exc_bit(c, "java/lang/SecurityException", 8, 0, "w33cd_rv",
                  lambda c=c: c.invokestatic("rbt/cap/Vfs", "revoke", "()I").op(OP_POP))
    c.u1(OP_ILOAD, 0).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "capDeniedTest", "()I", 4, 2, c)

    # public static int logAndUnlinkSmoke() -> guest-safe smoke test (does not revoke vfs cap)
    c = CodeBuilder(cb)
    c.ldc_str("[JVM] W33 log ok\n").invokestatic("rbt/cap/Log", "write", "(Ljava/lang/String;)I")
    c.iconst(17).branch(OP_IF_ICMPEQ, "sm_l1")
    c.iconst(-1).op(OP_IRETURN)
    c.label("sm_l1")
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 0)
    c.u1(OP_ALOAD, 0).iconst(0).iconst(79).op(OP_BASTORE)
    c.u1(OP_ALOAD, 0).iconst(1).iconst(10).op(OP_BASTORE)
    c.u1(OP_ALOAD, 0).iconst(2).invokestatic("rbt/cap/Log", "write", "([BI)I")
    c.iconst(2).branch(OP_IF_ICMPEQ, "sm_l2")
    c.iconst(-2).op(OP_IRETURN)
    c.label("sm_l2")
    c.ldc_str("reports/w33_tmp.txt").iconst(3).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J")
    c.u1(OP_LSTORE, 1)
    c.u1(OP_LLOAD, 1).invokestatic("rbt/cap/Vfs", "close", "(J)I").op(OP_POP)
    c.ldc_str("reports/w33_tmp.txt").invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I")
    c.branch(OP_IFEQ, "sm_u1")
    c.iconst(-3).op(OP_IRETURN)
    c.label("sm_u1")
    c.iconst(2).u1(OP_NEWARRAY, T_LONG).u1(OP_ASTORE, 3)
    c.ldc_str("reports/w33_tmp.txt").u1(OP_ALOAD, 3).invokestatic("rbt/cap/Vfs", "stat", "(Ljava/lang/String;[J)I")
    c.iconst(-1).branch(OP_IF_ICMPEQ, "sm_ok")
    c.iconst(-4).op(OP_IRETURN)
    c.label("sm_ok")
    c.iconst(1).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "logAndUnlinkSmoke", "()I", 4, 4, c)

    # public static int callListRoot() -> calls Vfs.list("") for host dirent hardening checks
    c = CodeBuilder(cb)
    c.ldc_str("").invokestatic("rbt/cap/Vfs", "list", "(Ljava/lang/String;)[Ljava/lang/String;").op(OP_ARRAYLENGTH).op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "callListRoot", "()I", 2, 0, c)

    # public static int callPkgReadOverflow() -> calls Pkg.readAsset on valid hello.txt with 4-byte buf
    c = CodeBuilder(cb)
    c.ldc_long(0xF694CE8DD5ED3057).ldc_long(0x69B458AD8C5C2657)
    c.invokestatic("rbt/cap/Pkg", "openAsset", "(JJ)J").u1(OP_LSTORE, 0)
    c.iconst(4).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 2)
    c.u1(OP_LLOAD, 0).op(OP_LCONST_0).u1(OP_ALOAD, 2)
    c.invokestatic("rbt/cap/Pkg", "readAsset", "(JJ[B)I").op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "callPkgReadOverflow", "()I", 6, 3, c)

    # public static int callVfsReadOverflow() -> calls Vfs.read with 4-byte buf
    c = CodeBuilder(cb)
    c.ldc_str("ovf.txt").iconst(3).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").u1(OP_LSTORE, 0)
    c.iconst(4).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 2)
    c.u1(OP_LLOAD, 0).op(OP_LCONST_0).u1(OP_ALOAD, 2)
    c.invokestatic("rbt/cap/Vfs", "read", "(JJ[B)I").op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "callVfsReadOverflow", "()I", 6, 3, c)

    # public static int callVfsWriteOverflow() -> calls Vfs.write with 4-byte buf
    c = CodeBuilder(cb)
    c.ldc_str("ovf.txt").iconst(3).invokestatic("rbt/cap/Vfs", "open", "(Ljava/lang/String;I)J").u1(OP_LSTORE, 0)
    c.iconst(4).u1(OP_NEWARRAY, T_BYTE).u1(OP_ASTORE, 2)
    c.u1(OP_LLOAD, 0).op(OP_LCONST_0).u1(OP_ALOAD, 2).iconst(4)
    c.invokestatic("rbt/cap/Vfs", "write", "(JJ[BI)I").op(OP_IRETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "callVfsWriteOverflow", "()I", 6, 3, c)

    return cb.build()


def build_wave33_malformed_ops() -> bytes:
    """Negative bytecode verification & unknown method tests for Wave 33."""
    cb = ClassBuilder("Wave33BadOps")

    c = CodeBuilder(cb)
    c.iconst(1).invokestatic("rbt/cap/Log", "write", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "logWriteStrNonStr", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_INT).iconst(1).invokestatic("rbt/cap/Log", "write", "([BI)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "logWriteBytesIntArr", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(2).u1(OP_NEWARRAY, T_BYTE).op(OP_ACONST_NULL).invokestatic("rbt/cap/Log", "write", "([BI)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "logWriteBytesBadLen", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(1).u1(OP_NEWARRAY, T_BYTE).invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "vfsUnlinkNonStr", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.iconst(7).invokestatic("rbt/cap/Vfs", "unlink", "(Ljava/lang/String;)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "vfsUnlinkIntArg", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.invokestatic("rbt/cap/Log", "flush", "()V").op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownLogMethod", "()V", 2, 0, c)

    c = CodeBuilder(cb)
    c.ldc_str("a.txt").iconst(1).invokestatic("rbt/cap/Vfs", "chmod", "(Ljava/lang/String;I)I").op(OP_POP).op(OP_RETURN)
    cb.add_method(ACC_PUBLIC | ACC_STATIC, "unknownVfsChmod", "()V", 2, 0, c)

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

    # 12. interfaces[0] points to Utf8 entry instead of Class
    icb = ClassBuilder("BadIfaceIdx")
    utf8_idx = icb.cp_utf8("NotAClass")
    icb.interfaces = [utf8_idx]
    bad_iface_index = icb.build()

    # 13. interfaces[0] out of constant pool bounds
    icb = ClassBuilder("BadIfaceOob")
    icb.interfaces = [999]
    bad_iface_oob = icb.build()

    # 14. interfaces[0] equals this_class (self-implementation)
    icb = ClassBuilder("BadIfaceSelf")
    icb.interfaces = [icb.this_class]
    bad_iface_self = icb.build()

    # 15. duplicate interface entry in interfaces[]
    icb = ClassBuilder("BadIfaceDup", interfaces=["BaseIface", "BaseIface"])
    bad_iface_dup = icb.build()

    # 16. array class in interfaces[] ("[I")
    icb = ClassBuilder("BadIfaceArr", interfaces=["[I"])
    bad_iface_arr = icb.build()

    # 17. truncated interfaces[] table (claims 3 entries, provides 1)
    icb = ClassBuilder("BadIfaceTrunc", interfaces=["BaseIface"])
    hdr = struct.pack(">IHHH", 0xCAFEBABE, icb.minor, icb.major, len(icb._cp))
    cp_bytes = b"".join(e for e in icb._cp[1:] if e is not None)
    bad_iface_trunc = (
        hdr + cp_bytes
        + struct.pack(">HHHHH", ACC_PUBLIC | ACC_SUPER, icb.this_class, icb.super_class, 3, icb.interfaces[0])
    )

    # 18. ACC_INTERFACE without ACC_ABSTRACT
    icb = ClassBuilder("BadIfaceFlags", access_flags=ACC_PUBLIC | ACC_INTERFACE)
    bad_iface_flags = icb.build()

    # 19. InterfaceMethodref.class_index points to Utf8 instead of Class
    icb = ClassBuilder("BadIfaceRefCls")
    u = icb.cp_utf8("NotAClass")
    nat = icb.cp_nat("foo", "()V")
    icb._add_cp(struct.pack(">BHH", CP_INTERFACE_METHODREF, u, nat))
    bad_iface_ref_cls = icb.build()

    # 20. InterfaceMethodref.name_and_type_index points to Class instead of NameAndType
    icb = ClassBuilder("BadIfaceRefNat")
    cidx = icb.cp_class("BaseIface")
    icb._add_cp(struct.pack(">BHH", CP_INTERFACE_METHODREF, cidx, cidx))
    bad_iface_ref_nat = icb.build()

    # 21. InterfaceMethodref with malformed method descriptor
    icb = ClassBuilder("BadIfaceRefDesc")
    icb.cp_interface_methodref("BaseIface", "foo", "(I")
    bad_iface_ref_desc = icb.build()

    # 22. InterfaceMethodref naming <init>
    icb = ClassBuilder("BadIfaceRefInit")
    icb.cp_interface_methodref("BaseIface", "<init>", "()V")
    bad_iface_ref_init = icb.build()

    # 23. InterfaceMethodref referencing array class "[I"
    icb = ClassBuilder("BadIfaceRefArr")
    icb.cp_interface_methodref("[I", "clone", "()V")
    bad_iface_ref_arr = icb.build()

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
        "BadIfaceIndex": bad_iface_index,
        "BadIfaceOob": bad_iface_oob,
        "BadIfaceSelf": bad_iface_self,
        "BadIfaceDup": bad_iface_dup,
        "BadIfaceArray": bad_iface_arr,
        "BadIfaceTrunc": bad_iface_trunc,
        "BadIfaceFlags": bad_iface_flags,
        "BadIfaceRefClass": bad_iface_ref_cls,
        "BadIfaceRefNat": bad_iface_ref_nat,
        "BadIfaceRefDesc": bad_iface_ref_desc,
        "BadIfaceRefInit": bad_iface_ref_init,
        "BadIfaceRefArray": bad_iface_ref_arr,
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
        "BaseIface": build_base_iface(),
        "SubIface": build_sub_iface(),
        "ExtraIface": build_extra_iface(),
        "ImplA": build_impl_a(),
        "ImplB": build_impl_b(),
        "ImplBChild": build_impl_b_child(),
        "IncompleteImpl": build_incomplete_impl(),
        "AbstractMethodImpl": build_abstract_method_impl(),
        "UnrelatedClass": build_unrelated_class(),
        "Wave3Test": build_wave3_test(),
        "Wave3BadOps": build_wave3_malformed_ops(),
        "Wave4Test": build_wave4_test(),
        "Wave4BadOps": build_wave4_malformed_ops(),
        "Wave5Test": build_wave5_test(),
        "Wave5BadOps": build_wave5_malformed_ops(),
        "Wave6Test": build_wave6_test(),
        "Wave6BadOps": build_wave6_malformed_ops(),
        "Wave7Test": build_wave7_test(),
        "Wave7BadOps": build_wave7_malformed_ops(),
        "Wave8Test": build_wave8_test(),
        "Wave8BadOps": build_wave8_malformed_ops(),
        "Wave10Test": build_wave10_test(),
        "Wave10BadOps": build_wave10_malformed_ops(),
        "Wave11Test": build_wave11_test(),
        "Wave11BadOps": build_wave11_malformed_ops(),
        "Wave12Test": build_wave12_test(),
        "Wave12BadOps": build_wave12_malformed_ops(),
        "Wave13Test": build_wave13_test(),
        "Wave13BadOps": build_wave13_malformed_ops(),
        "Wave14Test": build_wave14_test(),
        "Wave14BadOps": build_wave14_malformed_ops(),
        "DummyCharSeq": build_dummy_char_seq(),
        "Wave15Test": build_wave15_test(),
        "Wave15BadOps": build_wave15_malformed_ops(),
        "Wave16Test": build_wave16_test(),
        "Wave16BadOps": build_wave16_malformed_ops(),
        "Wave17Test": build_wave17_test(),
        "Wave17BadOps": build_wave17_malformed_ops(),
        "Wave18Test": build_wave18_test(),
        "Wave18BadOps": build_wave18_malformed_ops(),
        "Wave19Test": build_wave19_test(),
        "Wave19BadOps": build_wave19_malformed_ops(),
        "Wave20Test": build_wave20_test(),
        "Wave20BadOps": build_wave20_malformed_ops(),
        "Wave21Test": build_wave21_test(),
        "Wave21BadOps": build_wave21_malformed_ops(),
        "Wave22Test": build_wave22_test(),
        "Wave22BadOps": build_wave22_malformed_ops(),
        "Wave23Test": build_wave23_test(),
        "Wave23BadOps": build_wave23_malformed_ops(),
        "Wave24Test": build_wave24_test(),
        "Wave24BadOps": build_wave24_malformed_ops(),
        "Wave25Test": build_wave25_test(),
        "Wave25BadOps": build_wave25_malformed_ops(),
        "Wave26Test": build_wave26_test(),
        "Wave26BadOps": build_wave26_malformed_ops(),
        "Wave27Test": build_wave27_test(),
        "Wave27BadOps": build_wave27_malformed_ops(),
        "Wave28Test": build_wave28_test(),
        "Wave28BadOps": build_wave28_malformed_ops(),
        "Wave29Test": build_wave29_test(),
        "Wave29BadOps": build_wave29_malformed_ops(),
        "Wave30Test": build_wave30_test(),
        "Wave30BadOps": build_wave30_malformed_ops(),
        "Wave31Test": build_wave31_test(),
        "Wave31BadOps": build_wave31_malformed_ops(),
        "ArrayList": build_array_list(),
        "HashMap": build_hash_map(),
        "CapReportEntry": build_cap_report_entry(),
        "CapReportApp": build_cap_report_app(),
        "CapReportBadOps": build_cap_report_bad_ops(),
        "Wave33Test": build_wave33_test(),
        "Wave33BadOps": build_wave33_malformed_ops(),
        "CapLoadedDemo": build_cap_loaded_demo(),
        "EvilAmbient": build_evil_ambient_class(),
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
