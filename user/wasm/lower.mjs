// Translate a narrow core-Wasm profile, not a WebAssembly Component Model binary.
// Never splice names, custom sections, or other module text into the F# source.
import { closeSync, openSync, readSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const MAX_BYTES = 4096;
const MAX_OPS = 128;
const MAX_STACK = 16;
const MAX_LOCALS = 16;
const PAGE = 65536;

// Non-sign-extending integer loads and all integer stores, in bytes.
const loads = new Map([
    [0x28, [4, 'uint32']], [0x29, [8, 'uint64']],
    [0x2d, [1, 'uint32']], [0x2f, [2, 'uint32']],
    [0x31, [1, 'uint64']], [0x33, [2, 'uint64']], [0x35, [4, 'uint64']],
]);
const stores = new Map([
    [0x36, 4], [0x37, 8], [0x3a, 1], [0x3b, 2],
    [0x3c, 1], [0x3d, 2], [0x3e, 4],
]);

// Unsigned F# words preserve Wasm's wrapping arithmetic and logical shifts.
const binary = new Map([
    [0x6a, '+'], [0x6b, '-'], [0x6c, '*'],
    [0x71, '&&&'], [0x72, '|||'], [0x73, '^^^'],
    [0x74, '<<<'], [0x76, '>>>'],
    [0x7c, '+'], [0x7d, '-'], [0x7e, '*'],
    [0x83, '&&&'], [0x84, '|||'], [0x85, '^^^'],
    [0x86, '<<<'], [0x88, '>>>'],
]);
const comparison = new Map([
    [0x46, '='], [0x47, '<>'], [0x49, '<'], [0x4b, '>'], [0x4d, '<='], [0x4f, '>='],
    [0x51, '='], [0x52, '<>'], [0x54, '<'], [0x56, '>'], [0x58, '<='], [0x5a, '>='],
]);

function requireProfile(ok, reason) {
    if (!ok) throw new Error(reason);
}

// The engine validates section boundaries, LEB widths, UTF-8, indices and types.
// The second pass accepts only the profile below; it never instantiates the input.
export function lower(bytes, { linear = false, kernel } = {}) {
    // Naming a canvas kernel changes neither the selected ABI nor its
    // checks. The *host* supplies the module suffix, never the binary.
    if (kernel !== undefined) {
        requireProfile(typeof kernel === 'string' && /^[A-Z][A-Za-z0-9]{0,47}$/.test(kernel),
                       'expected a kernel name');
    }
    requireProfile(bytes.length <= MAX_BYTES, 'module exceeds byte limit');
    requireProfile(WebAssembly.validate(bytes), 'invalid WebAssembly');
    let pos = 0;
    function byte() {
        requireProfile(pos < bytes.length, 'unexpected end of module');
        return bytes[pos++];
    }
    function expect(value) {
        requireProfile(byte() === value, 'unsupported module layout');
    }
    function leb(signed = false) {
        let n = 0n, shift = 0n, b;
        do {
            b = byte();
            n |= BigInt(b & 127) << shift;
            shift += 7n;
        } while (b & 128);
        return signed && (b & 64) ? n - (1n << shift) : n;
    }
    function u32() { return Number(leb()); }
    function section(id) {
        expect(id);
        const size = u32();
        return pos + size;
    }
    function finish(end) {
        requireProfile(pos === end, 'unexpected section contents');
    }

    pos = 8; // validated magic and version
    let end = section(1); // exactly one type: (i64) -> i64
    [1, 0x60, 1, 0x7e, 1, 0x7e].forEach(expect);
    finish(end);
    if (linear) {
        end = section(2); // only rbt.call : i64 -> i64, at function index 0
        [1, 3, ...Buffer.from('rbt'), 4, ...Buffer.from('call'), 0, 0].forEach(expect);
        finish(end);
    }
    end = section(3); // one defined function of type 0
    expect(1);
    expect(0);
    finish(end);

    // The scalar profile accepts wasm-ld's inert zero-page memory. The
    // explicit host profile requires exactly one fixed, unshared page.
    const memory = bytes[pos] === 5;
    if (linear || memory) {
        end = section(5);
        if (linear) [1, 1, 1, 1].forEach(expect);
        else [1, 0, 0].forEach(expect);
        finish(end);
    }
    if (bytes[pos] === 6) {
        end = section(6);
        [1, 0x7f, 1, 0x41, 0, 0x0b].forEach(expect);
        finish(end);
    }
    end = section(7);
    function readExport(kind, index) {
        const length = u32();
        pos += length; // names have no meaning in either single-entry ABI
        expect(kind);
        expect(index);
    }
    expect(memory ? 2 : 1);
    if (memory) readExport(2, 0);
    readExport(0, linear ? 1 : 0);
    finish(end);

    end = section(10);
    expect(1);
    const size = u32();
    requireProfile(pos + size === end && end === bytes.length, 'expected one final body');

    // No branches: locals name immutable values. Overwriting a local cannot
    // change an earlier local.get still on the operand stack.
    const locals = ['arg'];
    const groups = u32();
    requireProfile(groups <= MAX_LOCALS, 'local declaration limit exceeded');
    for (let i = 0; i < groups; i++) {
        const count = u32(), type = byte();
        requireProfile(type === 0x7f || type === 0x7e, 'expected integer local');
        requireProfile(locals.length - 1 + count <= MAX_LOCALS, 'local limit exceeded');
        for (let j = 0; j < count; j++) locals.push(type === 0x7f ? '0u' : '0UL');
    }

    const lines = linear ? [
        '// Generated by user/wasm/lower.mjs --linear. None denotes a trap or a failed import.',
        `module Wasm${kernel ?? 'Memory'}`, '',
        'let run (memory: byte[]) (call: int64 -> int64 option) (word: int64) =',
        `    let mutable ok = memory.Length = ${PAGE}`,
    ] : kernel ? [
        '// Generated by user/wasm/lower.mjs --kernel from a scalar Wasm module.',
        `module Wasm${kernel}`, '', 'let run (word: int64) =',
    ] : ['module Component', '', 'let run (word: int64) ='];
    lines.push('    let arg = uint64 word');
    const stack = [];
    function emit(expr) {
        const name = `v${lines.length}`;
        lines.push(`    let ${name} =${expr.startsWith('\n') ? '' : ' '}${expr}`);
        stack.push(name);
    }
    function access(op) {
        // Reject extended memargs (e.g. explicit memory indices). A Wasm32
        // address plus its unsigned offset is a 33-bit sum, not a wrapped i32.
        requireProfile(u32() <= 3, 'unsupported memory alignment');
        const offset = u32();
        const store = stores.has(op);
        const value = store ? stack.pop() : null;
        const [width, type] = store ? [stores.get(op)] : loads.get(op);
        const addr = `a${lines.length}`;
        lines.push(`    let ${addr} = uint64 ${stack.pop()} + ${offset}UL`);
        // Guard the entire access, including unaligned stores. Earlier
        // effects survive a trap, but no later store or call may take place.
        const guard = `ok && ${addr} <= ${PAGE - width}UL`;
        if (store) {
            lines.push(`    if ${guard} then`, `        let p = int ${addr}`);
            for (let j = 0; j < width; j++) {
                const rhs = j ? `(${value} >>> ${8 * j})` : value;
                lines.push(`        memory.[p${j ? ` + ${j}` : ''}] <- byte ${rhs}`);
            }
            lines.push('    else ok <- false');
        } else {
            const terms = [`${type} memory.[p]`];
            for (let j = 1; j < width; j++) terms.push(`(${type} memory.[p + ${j}] <<< ${8 * j})`);
            emit(`
        if ${guard} then
            let p = int ${addr}
            ${terms.join(' ||| ')}
        else
            ok <- false
            ${type === 'uint32' ? '0u' : '0UL'}`);
        }
    }
    for (let i = 0; ; i++) {
        const op = byte();
        if (op === 0x0b) break;
        requireProfile(i < MAX_OPS, 'instruction limit exceeded');
        if (op === 0x20) { // local.get
            stack.push(locals[u32()]);
        } else if (op === 0x21 || op === 0x22) { // local.set / local.tee
            locals[u32()] = op === 0x21 ? stack.pop() : stack.at(-1);
        } else if (op === 0x41 || op === 0x42) { // i32.const / i64.const
            const n = leb(true);
            stack.push(op === 0x41 ? `${BigInt.asUintN(32, n)}u` : `${BigInt.asUintN(64, n)}UL`);
        } else if (op === 0xa7 || op === 0xad) { // i32.wrap_i64 / i64.extend_i32_u
            emit(`${op === 0xa7 ? 'uint32' : 'uint64'} ${stack.pop()}`);
        } else if (linear && (loads.has(op) || stores.has(op))) {
            access(op);
        } else if (linear && op === 0x10) {
            requireProfile(u32() === 0, 'only calls to the capability import are allowed');
            emit(`
        match (if ok then call (int64 ${stack.pop()}) else None) with
        | Some reply -> uint64 reply
        | None ->
            ok <- false
            0UL`);
        } else if (op === 0x1b) { // select
            const cond = stack.pop(), no = stack.pop(), yes = stack.pop();
            emit(`if ${cond} <> 0u then ${yes} else ${no}`);
        } else if (op === 0x45 || op === 0x50) { // eqz
            emit(`if ${stack.pop()} = ${op === 0x45 ? '0u' : '0UL'} then 1u else 0u`);
        } else if (comparison.has(op)) {
            const right = stack.pop(), left = stack.pop();
            emit(`if ${left} ${comparison.get(op)} ${right} then 1u else 0u`);
        } else {
            const operator = binary.get(op);
            requireProfile(operator, `unsupported opcode 0x${op.toString(16)}`);
            const right = stack.pop(), left = stack.pop();
            const shift = operator === '<<<' || operator === '>>>';
            const rhs = shift ? `(int (${right} &&& ${op === 0x74 || op === 0x76 ? '31u' : '63UL'}))` : right;
            emit(`${left} ${operator} ${rhs}`);
        }
        requireProfile(stack.length <= MAX_STACK, 'operand stack limit exceeded');
    }
    finish(end);
    requireProfile(stack.length === 1, 'expected one result');
    if (linear) lines.push(`    if ok then Some (int64 ${stack[0]}) else None`, '');
    else {
        lines.push(`    int64 ${stack[0]}`, '');
        if (!kernel) lines.push('let main () = run (Port.input ())', '');
    }
    return lines.join('\n');
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
    const linear = process.argv[2] === '--linear';
    const index = linear ? 3 : 2;
    const named = process.argv[index] === '--kernel';
    requireProfile(process.argv.length === index + (named ? 3 : 1),
                   'usage: lower.mjs [--linear] [--kernel NAME] INPUT.wasm');
    const fd = openSync(process.argv.at(-1), 'r');
    const buf = Buffer.alloc(MAX_BYTES + 1);
    let size = 0;
    try {
        while (size < buf.length) {
            const n = readSync(fd, buf, size, buf.length - size);
            if (!n) break;
            size += n;
        }
    } finally {
        closeSync(fd);
    }
    process.stdout.write(lower(buf.subarray(0, size), { linear, kernel: named ? process.argv[index + 1] : undefined }));
}
