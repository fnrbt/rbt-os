import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { get, fixture, sized, capability } from './fixture.mjs';
import { lower } from './lower.mjs';

const work = process.argv[2];
const bytes = readFileSync(`${work}/qr.wasm`);
const programs = [];
function compile(kernel, wasm) {
    const path = `${work}/Wasm${kernel}.fs`;
    writeFileSync(path, lower(wasm, { program: true, kernel }));
    programs.push(path);
}
compile('FreshQr', bytes);
const profile = { program: true, kernel: 'Test' };
const imports = [1, ...sized(Buffer.from('rbt')), ...sized(Buffer.from('read')), 0, 0];
const moduleWith = (ops, options) => fixture(ops, { type: 0x7f, imports, limits: [1, 1, 2], ...options });
function reject(ops, options, reason) {
    const wasm = moduleWith(ops, options);
    assert(WebAssembly.validate(wasm));
    assert.throws(() => lower(wasm, profile), reason);
}
reject(get, { imports: capability }, /layout/);
reject(get, { limits: [1, 1, 3] }, /layout/);
reject(get, { index: 0 }, /export capability/);
reject(get, { locals: [[64, 0x7f]] }, /local limit/);
reject([2, 0x40, ...get, 0x0c, 0, 0x0b, ...get], {}, /branch stack/);
reject([...get, 0x67], {}, /unsupported program opcode/);
assert.throws(() => lower(bytes, { ...profile, linear: true }), /own named profile/);
assert.throws(() => lower(bytes), /byte limit|layout/);
assert.throws(() => lower(bytes.subarray(0, -1), profile), /invalid WebAssembly/);

// Prove the second page isn't addressable before growth, and effective
// addresses don't wrap to the first page. A trap must precede the import.
const call = [0x10, 0];
compile('Grow', moduleWith([...get, 0x40, 0]));
compile('Bounds', moduleWith([...get, 0x2d, 0, 255, 255, 3, ...call]));
compile('Wrap', moduleWith([...get, 0x2d, 0, 255, 255, 255, 255, 15, ...call]));
compile('Division', moduleWith([0x41, 128, 128, 128, 128, 120, 0x41, 127, 0x6d, ...call]));
compile('Recursion', moduleWith([...get, 0x10, 1, ...call]));
compile('Infinite', moduleWith([3, 0x40, 0x0c, 0, 0x0b, ...get, ...call]));
compile('Overlap', moduleWith([
    ...get, 0x41, 129, 132, 140, 0, 0x36, 0, 0, // store 0x030201
    0x41, 1, ...get, 0x41, 3, 0xfc, 10, 0, 0, // copy [0,3) one byte right
    ...get, 0x28, 0, 0,
]));

const module = new WebAssembly.Module(bytes);
const vectors = [];
function encode(input) {
    let next = 0;
    const { qr, memory } = new WebAssembly.Instance(module, {
        rbt: { read(i) { assert.equal(i, next++); return input[i]; } },
    }).exports;
    const address = qr(input.length);
    assert.equal(next, input.length);
    assert(address > 0);
    assert.equal(memory.buffer.byteLength, 131072);
    const n = new Uint8Array(memory.buffer)[address];
    const matrix = Buffer.from(memory.buffer, address, 1 + Math.ceil(n * n / 8));
    for (const part of [input, matrix]) {
        const size = Buffer.alloc(4);
        size.writeInt32LE(part.length);
        vectors.push(size, part);
    }
    return matrix;
}
for (const length of [0, 1, 14, 15, 26, 27, 62, 63, 85, 107, 123, 153, 213]) {
    encode(Buffer.from(Array.from({ length }, (_, i) => i * 67 + length)));
}
function screen(board, moves, width, height, name) {
    let text = `Wasm Lights 1\nMoves: ${moves}\n`;
    for (let y = 0; y < 5; y++) {
        for (let x = 0; x < 5; x++) text += board & (1 << (y * 5 + x)) ? '#' : '.';
        text += '\n';
    }
    const matrix = encode(Buffer.from(text)), n = matrix[0];
    const scale = Math.floor(Math.min(width, height - 32) / (n + 8));
    const left = Math.floor((width - scale * n) / 2), top = Math.floor((height - 32 - scale * n) / 2);
    const pixels = Buffer.alloc(width * height, 2);
    for (let y = 0; y < n * scale; y++) {
        for (let x = 0; x < n * scale; x++) {
            const i = Math.floor(y / scale) * n + Math.floor(x / scale);
            if (matrix[1 + (i >> 3)] & (1 << (i & 7))) pixels[(top + y) * width + left + x] = 1;
        }
    }
    writeFileSync(`${work}/${name}.bin`, pixels);
    return pixels.reduce((h, v) => (Math.imul(h, 31) + v) | 0, 0);
}
const initial = 0xad836a;
const moved = [7, 11, 12, 13, 17].reduce((bits, i) => bits ^ (1 << i), initial);
screen(initial, 0, 480, 320, 'initial');
const expected = screen(moved, 1, 480, 320, 'moved');
screen(moved, 1, 220, 280, 'resized');
writeFileSync(`${work}/qr.bin`, Buffer.concat(vectors));

const source = file => fileURLToPath(new URL(file, import.meta.url));
const sources = ['../boxes/WasmProgram.fs', '../boxes/WasmQr.fs', '../boxes/WasmLights.fs',
    '../boxes/WasmHistory.fs', '../boxes/WasmLamp.fs', '../../lib/graphics/app_canvas.fs', '../apps/WasmApp.fs', 'QrProbe.fs'].map(source);
writeFileSync(`${work}/qr.fsx`, [...sources, ...programs, source('QrTests.fs')].map(file =>
    `#load ${JSON.stringify(file)}\n`).join('') + 'QrTests.run __SOURCE_DIRECTORY__\n');
execFileSync('dotnet', ['fsi', '--exec', `${work}/qr.fsx`], { stdio: 'inherit' });
const compiler = process.env.RBTC;
const [cmd, ...args] = compiler.endsWith('.dll') ? ['dotnet', compiler] : [compiler];
const output = execFileSync(cmd, [...args, '--run', '--entry', 'main', ...sources], { encoding: 'utf8' });
assert.match(output, new RegExp(`^result ${expected}$`, 'm'));
console.log(`Wasm QR: ${vectors.length / 4} matrices, growth, traps, denied input, share/undo, native canvas matched V8`);
