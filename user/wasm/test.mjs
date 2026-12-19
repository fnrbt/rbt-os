import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { lower } from './lower.mjs';

const work = process.argv[2];
const port = fileURLToPath(new URL('../boxes/Port.fs', import.meta.url));
const raster = fileURLToPath(new URL('../../../rbt-renderer/PixelRaster.fs', import.meta.url));
const inputs = [0n, 1n, 42n, 4294967338n, 31n, 32n, 33n, 63n, 64n, 65n, 1n << 63n, (1n << 64n) - 1n];

// Check the generated word function against an independent Wasm runtime.
// Only instantiate our own test fixtures, not arbitrary build.sh inputs.
function compare(bytes, { entry = 'fold', cases = inputs, reference } = {}) {
    writeFileSync(`${work}/Component.fs`, lower(bytes));
    const run = new WebAssembly.Instance(new WebAssembly.Module(bytes)).exports[entry];
    // Send binary pairs so FSI compiles one check, not one per pixel.
    const vectors = Buffer.alloc(16 * cases.length);
    let offset = 0;
    for (const input of cases) {
        const result = BigInt.asUintN(64, run(input));
        if (reference) assert.equal(result, BigInt.asUintN(64, reference(input)));
        offset = vectors.writeBigUInt64LE(input, offset);
        offset = vectors.writeBigUInt64LE(result, offset);
    }
    writeFileSync(`${work}/vectors.bin`, vectors);
    writeFileSync(`${work}/check.fsx`, `#load ${JSON.stringify(port)}
#load "Component.fs"
${entry === 'blend' ? `#load ${JSON.stringify(raster)}` : ''}
let check () =
    use data = new System.IO.BinaryReader(System.IO.File.OpenRead(__SOURCE_DIRECTORY__ + "/vectors.bin"))
    while data.BaseStream.Position < data.BaseStream.Length do
        let input = data.ReadUInt64()
        let wasm = data.ReadUInt64()
        let actual = uint64 (Component.run (int64 input))
        let expected = ${entry === 'blend' ? 'uint64 (Rbt.Renderer.PixelRaster.blend (uint32 (input >>> 32)) (uint32 input))' : 'wasm'}
        if actual <> wasm || wasm <> expected then
            failwithf "input %016X: lowered %016X, Wasm %016X, expected %016X" input actual wasm expected
check ()
`);
    execFileSync('dotnet', ['fsi', '--exec', `${work}/check.fsx`], { stdio: 'inherit' });
}

const fold = readFileSync(`${work}/fold.wasm`);
compare(fold, { reference: x => (x ^ (x >> 32n)) * 7n + 11n });

// Include the boxed renderer probe, transparent with stray RGB, and every
// source alpha x destination blue value with other premultiplied lanes varying.
const pixels = [
    0n, 0x80004080ffff0000n, 0x80004080ff00ff00n, 0x00000000ff123456n,
    0xff123456ffffffffn, 0x00abcdef12345678n, 0xffffffffffffffffn,
];
for (let a = 0; a < 256; a++) {
    for (let d = 0; d < 256; d++) {
        const src = a * 0x01010000 + (a >> 1) * 256 + Math.min(a, d);
        const dst = d * 0x01000001 + (d >> 1) * 65536 + (d - Math.min(a, d)) * 256;
        pixels.push((BigInt(src) << 32n) | BigInt(dst));
    }
}
compare(readFileSync(`${work}/blend.wasm`), { entry: 'blend', cases: pixels });
console.log(`Wasm and lowered blend matched PixelRaster on ${pixels.length} pixel pairs`);

// Small valid core modules, including unsupported features. Fixture lengths
// here fit in two unsigned LEB bytes.
function sized(bytes) {
    const n = bytes.length;
    return n < 128 ? [n, ...bytes] : [128 | (n & 127), n >> 7, ...bytes];
}
const get = [0x20, 0];
const capability = [1, ...sized(Buffer.from('rbt')), ...sized(Buffer.from('call')), 0, 0];
function fixture(ops, { imports, limits, type = 0x7e, locals = [], index = imports ? 1 : 0 } = {}) {
    return Buffer.from([
        0, 97, 115, 109, 1, 0, 0, 0,
        1, ...sized([1, 0x60, 1, type, 1, type]),
        ...(imports ? [2, ...sized(imports)] : []),
        3, ...sized([1, 0]),
        ...(limits ? [5, ...sized([1, ...limits])] : []),
        7, ...sized([limits ? 2 : 1, ...(limits ? [6, ...Buffer.from('memory'), 2, 0] : []), 4, ...Buffer.from('fold'), 0, index]),
        10, ...sized([1, ...sized([locals.length, ...locals.flat(), ...ops, 0x0b])]),
    ]);
}

// Subtract a negative constant, shift by the low 6 bits of the input,
// then mask and set bits. Includes wraparound and variable shift counts.
compare(fixture([...get, 0x42, 0x7f, 0x7d, ...get, 0x86, 0x42, 0x7e, 0x83, 0x42, 1, 0x84]));

// Keep the old local on the stack across set, use a zero-initialized local,
// and select on a non-boolean i32. Variable i32 shifts mask off all but 5 bits.
compare(fixture([
    ...get, 0xa7, 0x22, 1,                 // wrap; tee 1
    0x41, 0x7f, 0x21, 1,                   // local 1 := -1
    0x20, 1, 0x6b, ...get, 0xa7, 0x74,     // (old - local 1) << input
    0xad, 0x20, 2, ...get, 0xa7, 0x1b,     // extend; select shifted or local 2
], { locals: [[1, 0x7f], [1, 0x7e]] }));

function reject(bytes, reason, linear = false) {
    assert(WebAssembly.validate(bytes), 'rejection fixture must be valid Wasm');
    assert.throws(() => lower(bytes, { linear }), reason);
}
reject(fixture(get, { imports: capability }), /layout/);
reject(fixture(get, { type: 0x7f }), /layout/);
reject(fixture([0x03, 0x40, 0x0c, 0, 0x0b, ...get]), /opcode 0x3/); // loop
reject(fixture([...get, 0x10, 0]), /opcode 0x10/); // recursive call
reject(fixture(get, { limits: [0, 1] }), /layout/); // nonempty memory, even if unused
reject(fixture([0x3f, 0, 0xad], { limits: [0, 0] }), /opcode 0x3f/); // memory.size; i64.extend_i32_u
reject(fixture([0x41, 0, 0x29, 3, 0], { limits: [0, 0] }), /opcode 0x29/); // i64.load
reject(fixture([0x41, 0, ...get, 0x37, 3, 0, ...get], { limits: [0, 0] }), /opcode 0x37/); // i64.store
reject(fixture([...get, 0xa7, 0x41, 0, 0x6e, 0xad]), /opcode 0x6e/); // i32.div_u
reject(fixture([...get, 0xa7, 0xac]), /opcode 0xac/); // unsupported signed extension
reject(fixture(get, { locals: [[1, 0x7d]] }), /integer local/);
reject(fixture(get, { locals: [[9, 0x7f], [8, 0x7e]] }), /local limit/);
reject(fixture(get, { locals: Array(17).fill([0, 0x7f]) }), /declaration limit/);
reject(fixture([...get, 0x42, 0, 0x80]), /opcode 0x80/); // trapping division
reject(fixture([...Array(17).fill(get).flat(), ...Array(16).fill(0x7c)]), /stack limit/);
const additions = n => fixture([...get, ...Array(n).fill([...get, 0x7c]).flat()]);
reject(additions(64), /instruction limit/);
reject(additions(1400), /byte limit/);
assert.throws(() => lower(fold.subarray(0, -1)), /invalid WebAssembly/);
assert.throws(() => lower(fixture([0x7c])), /invalid WebAssembly/); // stack underflow
console.log('Wasm/F# word semantics and profile rejections passed');

// Compare all observable effects, not just the returned word. In particular,
// a trapping store must not partially change memory or erase an earlier call.
const checkedIn = fileURLToPath(new URL('../boxes/WasmMemory.fs', import.meta.url));
const blend = new WebAssembly.Instance(new WebAssembly.Module(readFileSync(`${work}/blend.wasm`))).exports.blend;
const seed = Buffer.alloc(65536);
for (let i = 0; i < seed.length; i++) seed[i] = i * 37 + 13;
seed.writeBigUInt64LE(0xffff000080004080n, 3); // boxed Renderer/1 sample, unaligned
writeFileSync(`${work}/seed.bin`, seed);
const literal = x => `0x${BigInt.asUintN(64, x).toString(16)}UL`;

function compareLinear(bytes, offsets, entry = 'fold') {
    const composite = entry === 'composite';
    const denied = new Error('denied');
    let calls, deny;
    const { exports } = new WebAssembly.Instance(new WebAssembly.Module(bytes), {
        rbt: { call(input) {
            calls.push(input);
            if (deny) throw denied;
            return composite ? blend(input) : input ^ 0xfedcba9876543210n;
        } },
    });
    const page = Buffer.from(exports.memory.buffer);
    const checks = [];
    for (const offset of offsets) {
        for (deny of [false, true]) {
            page.set(seed);
            calls = [];
            let result = 'None';
            try {
                result = `(Some ${literal(exports[entry](offset))})`;
            } catch (error) {
                if (error !== denied && !(error instanceof WebAssembly.RuntimeError)) throw error;
            }
            const changes = [];
            for (let i = 0; i < page.length; i++) {
                if (page[i] !== seed[i]) changes.push(`${i}, ${page[i]}uy`);
            }
            checks.push(`check ${literal(offset)} ${deny} [|${calls.map(literal).join('; ')}|] ${result} [|${changes.join('; ')}|]`);
        }
    }
    const generated = `${work}/WasmMemory.fs`;
    writeFileSync(generated, lower(bytes, { linear: true }));
    for (const source of composite ? [generated, checkedIn] : [generated]) {
        writeFileSync(`${work}/linear.fsx`, `#load ${JSON.stringify(source)}
${composite ? `#load ${JSON.stringify(raster)}` : ''}
let seed = System.IO.File.ReadAllBytes(__SOURCE_DIRECTORY__ + "/seed.bin")
let check input deny calls result changes =
    let memory = Array.copy seed
    let expected = Array.copy seed
    for i, value in changes do expected.[i] <- value
    let seen = ResizeArray<uint64>()
    let port word =
        let pair = uint64 word
        seen.Add pair
        if deny then None
        else Some (int64 (${composite ? 'Rbt.Renderer.PixelRaster.blend (uint32 (pair >>> 32)) (uint32 pair)' : 'pair ^^^ 0xfedcba9876543210UL'}))
    let actual = WasmMemory.run memory port (int64 input) |> Option.map uint64
    if actual <> result || seen.ToArray() <> calls || memory <> expected then
        failwithf "input %016X deny=%b: expected %A/%A, got %A/%A, memory match=%b" input deny result calls actual seen (memory = expected)
${checks.join('\n')}
for size in [65535; 65537] do
    let memory = Array.create size 0xa5uy
    let result = WasmMemory.run memory (fun _ -> failwith "unexpected import") 0L
    if result <> None || Array.exists ((<>) 0xa5uy) memory then failwith "wrong-size page accepted"
`);
        execFileSync('dotnet', ['fsi', '--exec', `${work}/linear.fsx`], { stdio: 'inherit' });
    }
}

const composite = readFileSync(`${work}/composite.wasm`);
compareLinear(composite, [0n, 3n, 0x100000003n, 65524n, 65525n, 65528n, 65529n, 65533n, 0xffffffffn], 'composite');
const linear = { imports: capability, limits: [1, 1, 1] };
const address = [...get, 0xa7];
const call = [0x10, 0];
const widths = [[0x28, 0x36], [0x29, 0x37], [0x2d, 0x3a], [0x2f, 0x3b], [0x31, 0x3c], [0x33, 0x3d], [0x35, 0x3e]];
// Send each load through the import and use its reply for the next store.
const ops = [...get, 0x21, 1];
for (const [i, [load, store]] of widths.entries()) {
    const narrow = load === 0x28 || load === 0x2d || load === 0x2f;
    ops.push(...address, 0x20, 1, ...(narrow ? [0xa7] : []), store, 0, 8 * i,
             ...address, load, 0, 8 * i, ...(narrow ? [0xad] : []), ...call, 0x21, 1);
}
compareLinear(fixture([...ops, 0x20, 1], { ...linear, locals: [[1, 0x7e]] }),
              [0xfedcba98000001ffn, 65532n, 65533n, 0xffffffffn]);
// Effective address 1 + 0xffffffff must trap, not wrap to byte zero.
compareLinear(fixture([...address, 0x31, 0, 255, 255, 255, 255, 15, ...call], linear), [1n]);
reject(composite, /layout/); // never grant imports through the scalar path
reject(fold, /layout/, true);
reject(fixture(get, { ...linear, imports: [1, ...sized(Buffer.from('rbt')), ...sized(Buffer.from('open')), 0, 0] }), /layout/, true);
reject(fixture(get, { ...linear, index: 0 }), /layout/, true); // cannot re-export the imported function
for (const limits of [[0, 1], [1, 0, 1], [1, 1, 2], [3, 1, 1]]) {
    reject(fixture(get, { ...linear, limits }), /layout/, true);
}
reject(fixture([...get, 0x10, 1], linear), /capability import/, true);
reject(fixture([...address, 0x40, 0, 0xad], linear), /opcode 0x40/, true); // memory.grow
reject(fixture([...address, 0x2c, 0, 0, 0xad], linear), /opcode 0x2c/, true); // signed load
console.log('Wasm/F# linear memory, capability calls, traps and profile rejections passed');
