import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { lower } from './lower.mjs';

const work = process.argv[2];
const bytes = readFileSync(`${work}/lights.wasm`);
for (const kernel of ['', 'lights', 'A\nopen File', 'A.B', 'A'.repeat(49)]) {
    assert.throws(() => lower(bytes, { kernel }), /kernel name/);
}
assert.throws(() => lower(bytes, { linear: true, kernel: 'Lights' }), /scalar kernel/);

// Exercise fresh lowering and the committed OS kernels in the same FSI run.
function compile(name, wasm) {
    const kernel = `Test${name}`;
    writeFileSync(`${work}/Wasm${kernel}.fs`, lower(wasm, { kernel }));
    return new WebAssembly.Instance(new WebAssembly.Module(wasm)).exports[name.toLowerCase()];
}
const lights = compile('Lights', bytes);
const lamp = compile('Lamp', readFileSync(`${work}/lamp.wasm`));

// Independent coordinate model, including all four borders and the solved lock.
function press(board, tile) {
    if (!board) return 0;
    for (let i = 0; i < 25; i++) {
        const dx = Math.abs(i % 5 - tile % 5);
        const dy = Math.abs(Math.floor(i / 5) - Math.floor(tile / 5));
        if (dx + dy <= 1) board ^= 1 << i;
    }
    return board;
}
const puzzles = [0xad836a, 0x1fdbb7f, 0x1358b75];
for (const [level, solution] of [[6, 8, 16, 18], [0, 4, 7, 12, 17, 20, 24], [0, 6, 7, 9, 10, 11, 13, 17, 18, 21, 24]].entries()) {
    const result = solution.reduce((board, tile) => lights(board | (BigInt(tile) << 32n)), BigInt(puzzles[level]));
    assert.equal(result, 0n);
}
const cases = [];
for (const board of [0, 1, 0x1ffffff, ...puzzles]) {
    for (let action = 0; action < 28; action++) {
        const input = BigInt(board) | (BigInt(action) << 32n);
        const actual = lights(input);
        assert.equal(actual, BigInt(action < 25 ? press(board, action) : puzzles[action - 25]));
        cases.push(`check ${input}L ${actual}L`);
    }
}

// Send complete logical frames, not a few selected colors, to the native host test.
const frames = [[puzzles[0], 12], [press(puzzles[0], 12), 12], [puzzles[0], 13],
                [press(puzzles[0], 13), 13], [puzzles[1], 12], [puzzles[2], 12], [0, 18]];
const pixels = Buffer.alloc(frames.length * 50 * 50 * 4);
let offset = 0;
for (const [board, cursor] of frames) {
    for (let y = 0; y < 50; y++) {
        for (let x = 0; x < 50; x++) {
            const tile = Math.floor(y / 10) * 5 + Math.floor(x / 10);
            const sprite = tile | (cursor << 8) | ((x % 10) << 16) | ((y % 10) << 24);
            const color = lamp(BigInt(board) | (BigInt(sprite) << 32n));
            offset = pixels.writeUInt32LE(Number(color), offset);
        }
    }
}
writeFileSync(`${work}/frames.bin`, pixels);
const load = path => `#load ${JSON.stringify(fileURLToPath(new URL(path, import.meta.url)))}`;
writeFileSync(`${work}/app.fsx`, `#load "WasmTestLights.fs"
#load "WasmTestLamp.fs"
${load('../boxes/WasmLights.fs')}
${load('../boxes/WasmLamp.fs')}
${load('../../os/app_canvas.fs')}
${load('../../os/wasm_app.fs')}
${load('AppTests.fs')}
let check input expected =
    if WasmTestLights.run input <> expected || WasmLights.run input <> expected then
        failwithf "Puzzle mismatch at %016X" input
${cases.join('\n')}
let scenes = [|${frames.map(([board, cursor]) => `${board}L ||| (${cursor}L <<< 40)`).join('; ')}|]
AppTests.play scenes (System.IO.File.ReadAllBytes(__SOURCE_DIRECTORY__ + "/frames.bin"))
`);
execFileSync('dotnet', ['fsi', '--exec', `${work}/app.fsx`], { stdio: 'inherit' });
console.log(`Wasm Lights: ${cases.length} transitions, ${frames.length} frames, input, resize and win passed`);
