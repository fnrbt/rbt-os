// Small valid core modules, including unsupported features. Fixture lengths
// here fit in two unsigned LEB bytes.
export function sized(bytes) {
    const n = bytes.length;
    return n < 128 ? [n, ...bytes] : [128 | (n & 127), n >> 7, ...bytes];
}
export const get = [0x20, 0];
export const capability = [1, ...sized(Buffer.from('rbt')), ...sized(Buffer.from('call')), 0, 0];
export function fixture(ops, { imports, limits, type = 0x7e, locals = [], index = imports ? 1 : 0 } = {}) {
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
