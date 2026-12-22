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
OP_BASTORE = 0x54
OP_POP = 0x57
OP_POP2 = 0x58
OP_DUP = 0x59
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
OP_ARRAYLENGTH = 0xBE
OP_ATHROW = 0xBF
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
