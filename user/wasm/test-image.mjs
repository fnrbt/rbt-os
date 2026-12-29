import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { lower } from './lower.mjs';
import { capability, fixture, get } from './fixture.mjs';

const work = process.argv[2];
const wasm = readFileSync(`${work}/dither.wasm`);
const profile = { page: true, kernel: 'TestDither' };
writeFileSync(`${work}/WasmTestDither.fs`, lower(wasm, profile));
assert.throws(() => lower(wasm), /layout/);
assert.throws(() => lower(wasm, { linear: true }), /layout/);
assert.throws(() => lower(wasm, { ...profile, linear: true }), /no imports/);
const limits = [1, 1, 1];
function reject(bytes, reason) {
    assert(WebAssembly.validate(bytes));
    assert.throws(() => lower(bytes, profile), reason);
}
reject(fixture(get, { imports: capability, limits }), /layout/);
reject(fixture(get, { limits: [0, 1] }), /layout/);
const loop = [0x03, 0x40], again = [0x41, 1, 0x0d, 0, 0x0b];
reject(fixture([...loop, ...loop, ...again, ...again, ...get], { limits }), /void loop/);
reject(fixture([...loop, 0x0b, ...get], { limits }), /back edge/);
reject(fixture([...get, ...loop, ...again], { limits }), /empty-stack/);
reject(fixture([...get, 0x10, 0], { limits }), /opcode 0x10/);
// Count down in the parameter. The comparison uses a local.get captured
// before the tee. Only normal completion may write the final marker.
const countdown = fixture([
    ...loop, ...get, ...get, 0x42, 1, 0x7d, 0x22, 0, 0xa7,
    0x41, 1, 0x3a, 0, 0, 0x42, 1, 0x52, 0x0d, 0, 0x0b,
    0x41, 0, 0x41, 2, 0x3a, 0, 0, ...get,
], { limits });
writeFileSync(`${work}/WasmCountdown.fs`, lower(countdown, { page: true, kernel: 'Countdown' }));

// Independent signed reference: scatter errors forward into a full image,
// rather than gathering a biased sliding window as the Wasm scanline does.
function reference(width, height, rgb) {
    const stride = Math.ceil(width / 8), raster = Buffer.alloc(stride * height);
    const errors = new Int32Array(width * height);
    for (let y = 0; y < height; y++) {
        for (let x = 0; x < width; x++) {
            const i = y * width + x;
            const gray = Math.round((77 * rgb[i * 4 + 2] + 150 * rgb[i * 4 + 1] + 29 * rgb[i * 4]) / 256);
            const value = gray + Math.round(errors[i] / 16);
            if (value < 128) raster[y * stride + (x >> 3)] |= 128 >> (x & 7);
            const error = value < 128 ? value : value - 255;
            if (x + 1 < width) errors[i + 1] += 7 * error;
            if (y + 1 < height) {
                if (x) errors[i + width - 1] += 3 * error;
                errors[i + width] += 5 * error;
                if (x + 1 < width) errors[i + width + 1] += error;
            }
        }
    }
    return raster;
}

const { dither, memory } = new WebAssembly.Instance(new WebAssembly.Module(wasm)).exports;
const page = Buffer.from(memory.buffer), vectors = [];
let total = 0;
function image(w, h, pixel) {
    const header = Buffer.alloc(8), rgb = Buffer.alloc(4 * w * h);
    header.writeInt32LE(w, 0);
    header.writeInt32LE(h, 4);
    for (let i = 0; i < w * h; i++) rgb.writeUInt32LE(pixel(i) >>> 0, i * 4);
    const expected = reference(w, h, rgb), stride = Math.ceil(w / 8);
    page.fill(0xa5);
    page.fill(128, 32768, 32768 + w + 1);
    for (let y = 0; y < h; y++) {
        rgb.copy(page, 0, y * w * 4, (y + 1) * w * 4);
        assert.equal(dither(BigInt(w)), BigInt(stride));
        assert.deepEqual(page.subarray(40961, 40961 + stride), expected.subarray(y * stride, (y + 1) * stride), `row ${y} of ${w}x${h}`);
    }
    vectors.push(header, rgb, expected);
    total += w * h;
}
image(17, 2, i => i < 17 ? 0 : 0xffffff);
image(257, 32, i => (i % 256) * 0x010101);
for (const w of [1, 2, 3, 4, 5, 6, 7, 8, 9, 15, 16, 31, 400, 8191, 8192]) {
    image(w, w === 400 ? 240 : 13, i => Math.imul(i + w, 0x9e3779b1));
}
writeFileSync(`${work}/images.bin`, Buffer.concat(vectors));
const sources = ['../boxes/WasmDither.fs', '../boxes/WasmMono.fs', '../../lib/graphics/app_canvas.fs',
    '../../../rbt-image-edit/src/Rbt.ImageEdit.App/ImageEditCore.fs', '../apps/ImageApp.fs', 'ImageTests.fs'];
writeFileSync(`${work}/images.fsx`, `#load "WasmTestDither.fs"
#load "WasmCountdown.fs"
${sources.map(path => `#load ${JSON.stringify(fileURLToPath(new URL(path, import.meta.url)))}`).join('\n')}
ImageTests.run (__SOURCE_DIRECTORY__ + "/images.bin")
`);
execFileSync('dotnet', ['fsi', '--exec', `${work}/images.fsx`], { stdio: 'inherit' });
console.log(`Wasm Mono: ${vectors.length / 3} images (${total} pixels), loop limits, editor zoom, history and restoration passed`);
