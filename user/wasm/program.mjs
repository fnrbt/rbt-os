// Compile a larger core-Wasm profile to WasmProgram's private instruction
// format. WebAssembly.validate has already proved types, indices and lengths.
// Resolve calls, control flow and stack bounds here, never in the guest.
export const MAX_PROGRAM_BYTES = 32768;

export function lowerProgram(kernel, { byte, expect, leb, u32, section, finish, peek, position, size, check }) {
    const i32 = 0x7f;
    const signed = () => Number(BigInt.asIntN(32, leb(true)));
    function initial() {
        expect(0x41);
        const value = signed();
        expect(0x0b);
        return value;
    }
    let end = section(1);
    const types = [];
    for (let n = u32(); n > 0; n--) {
        expect(0x60);
        const args = u32();
        check(args <= 64, 'too many parameters');
        for (let i = 0; i < args; i++) expect(i32);
        const results = u32();
        check(results <= 1, 'multiple results');
        if (results) expect(i32);
        types.push({ args, results });
    }
    finish(end);
    function unary(type) {
        check(type.args === 1 && type.results === 1, 'expected i32 -> i32');
    }
    end = section(2);
    [1, 3, ...Buffer.from('rbt'), 4, ...Buffer.from('read'), 0].forEach(expect);
    const functions = [types[u32()]];
    unary(functions[0]);
    finish(end);
    end = section(3);
    for (let n = u32(); n > 0; n--) functions.push(types[u32()]);
    finish(end);
    end = section(5);
    [1, 1, 1, 2].forEach(expect); // private unshared 1..2 pages
    finish(end);
    let global = 0;
    if (peek() === 6) {
        end = section(6);
        [1, i32, 1].forEach(expect);
        global = initial();
        finish(end);
    }
    end = section(7);
    expect(2);
    function exported(kind) {
        for (let n = u32(); n > 0; n--) byte(); // ignore the name
        expect(kind);
        return u32();
    }
    exported(2);
    const entry = exported(0);
    check(entry > 0, 'cannot export capability');
    unary(functions[entry]);
    finish(end);

    // Low byte: opcode. High 24 bits: local index, absolute PC or small
    // operand. Full-width constants and memarg offsets follow as words.
    const code = [], addresses = [], calls = [];
    function emit(op, operand = 0) { code.push(op | (operand << 8)); }
    function body({ args, results }) {
        const length = u32(), limit = position() + length;
        let locals = 0;
        for (let n = u32(); n > 0; n--) {
            locals += u32();
            check(locals + args <= 64, 'local limit exceeded');
            const type = byte();
            check(type === i32 || type === 0x7e, 'expected integer local');
        }
        emit(args, locals);
        let height = 0;
        const blocks = [];
        function block(loop, result) {
            blocks.push({ loop, result, height, start: code.length, branches: [] });
        }
        function target() {
            const b = blocks.at(-1 - u32());
            // Reject branches that would silently discard intermediate values.
            check(height === b.height + (b.loop ? 0 : b.result), 'branch stack mismatch');
            b.branches.push(code.length - 1);
        }
        block(false, results);
        while (blocks.length) {
            const op = byte();
            if (op === 0x02 || op === 0x03) {
                const type = byte();
                check(type === 0x40 || type === i32, 'expected void or i32 block');
                block(op === 0x03, Number(type === i32));
            } else if (op === 0x0b) {
                const b = blocks.pop();
                for (const pc of b.branches) code[pc] |= (b.loop ? b.start : code.length) << 8;
                height = b.height + b.result;
            } else if (op === 0x0c || op === 0x0d) {
                if (op === 0x0d) height--;
                emit(op);
                target();
            } else if (op === 0x0e) {
                height--;
                const count = u32();
                emit(op, count);
                for (let i = 0; i <= count; i++) { emit(0); target(); }
            } else if (op === 0x0f) {
                emit(op, results);
            } else if (op === 0x10) {
                const fn = u32();
                height += functions[fn].results - functions[fn].args;
                if (fn === 0) emit(0x01); // sole capability, not a function PC
                else {
                    calls.push([code.length, fn]);
                    emit(op);
                }
            } else if (op === 0x1b) {
                height -= 2;
                emit(op);
            } else if (op >= 0x20 && op <= 0x24) {
                height += op === 0x22 ? 0 : op === 0x20 || op === 0x23 ? 1 : -1;
                emit(op, u32());
            } else if ([0x28, 0x29, 0x2c, 0x2d, 0x36, 0x37, 0x3a].includes(op)) {
                check(u32() <= 3, 'unsupported memory alignment');
                if (op >= 0x36) height -= 2;
                emit(op);
                code.push(u32());
            } else if (op === 0x3f || op === 0x40) {
                expect(0);
                if (op === 0x3f) height++;
                emit(op);
            } else if (op === 0x41 || op === 0x42) {
                height++;
                const value = leb(true);
                emit(op);
                code.push(Number(BigInt.asIntN(32, value)));
                if (op === 0x42) code.push(Number(BigInt.asIntN(32, value >> 32n)));
            } else if (op === 0x45 || op === 0xc0) {
                emit(op);
            } else if ((op >= 0x46 && op <= 0x4f) || (op >= 0x6a && op <= 0x77 && op !== 0x6f)) {
                height--;
                emit(op);
            } else if (op === 0xfc) {
                const sub = u32();
                check(sub === 10 || sub === 11, 'unsupported bulk operation');
                expect(0);
                if (sub === 10) expect(0);
                height -= 3;
                emit(op, sub);
            } else throw new Error(`unsupported program opcode 0x${op.toString(16)}`);
            if ([0x0c, 0x0e, 0x0f].includes(op)) check(peek() === 0x0b, 'unreachable instructions');
            check(height >= 0 && height <= 64, 'operand stack limit exceeded');
        }
        emit(0x0f, results);
        finish(limit);
    }
    end = section(10);
    const count = u32();
    for (let fn = 1; fn <= count; fn++) {
        addresses[fn] = code.length;
        body(functions[fn]);
    }
    for (const [pc, fn] of calls) code[pc] |= addresses[fn] << 8;
    finish(end);
    let offset = 0, data = '';
    if (peek() === 11) {
        end = section(11);
        [1, 0].forEach(expect);
        offset = initial();
        const length = u32();
        check(offset >= 0 && offset + length <= 65536, 'data segment out of bounds');
        data = Buffer.from(Array.from({ length }, byte)).toString('hex');
        finish(end);
    }
    finish(size);
    const hex = code.map(v => (v >>> 0).toString(16).padStart(8, '0')).join('');
    const literal = text => '"' + (text.match(/.{1,112}/g) ?? []).join('\\\n        ') + '"';
    return `// Generated by user/wasm/lower.mjs --program. See WasmProgram for the instruction format.
module Wasm${kernel}

let run read length =
    WasmProgram.run ${addresses[entry]} (${global}) ${offset}
        ${literal(data)}
        ${literal(hex)}
        read length
`;
}
