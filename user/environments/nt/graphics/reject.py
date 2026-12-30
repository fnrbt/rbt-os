#!/usr/bin/env python3
"""Usage: python3 -B reject.py UNSUPPORTED_H D3D9_H OUTPUT

Generates NtRejections.fs: IDirect3DDevice9 methods that fail with D3DERR_NOTAVAILABLE.
The methods are those the production provider rejects by name in unsupported.h, less the ones
this environment implements. Slots and signatures come from the SDK's d3d9.h.
Anything unexpected in either header is an error, and then there is no output.
"""
import os
import re
import sys

INTERFACE = 'IDirect3DDevice9'
METHOD_COUNT = 119

# In unsupported.h, but implemented by NtSurfaces.fs or NtMethods.fs.
IMPLEMENTED = frozenset((
    'GetBackBuffer', 'GetRenderTargetData', 'CreateOffscreenPlainSurface', 'SetScissorRect',
    'GetScissorRect', 'GetRenderTarget', 'GetDepthStencilSurface'))

# Slots that the handwritten modules also rely on.
KNOWN_SLOTS = {
    'QueryInterface': 0, 'Reset': 16, 'GetBackBuffer': 18, 'GetRenderTargetData': 32,
    'CreateOffscreenPlainSurface': 36, 'GetStreamSource': 101, 'CreateQuery': 118}

# Types passed by value in an integer register or stack slot.
INTEGERS = frozenset((
    'UINT', 'INT', 'DWORD', 'BOOL', 'WINBOOL', 'D3DCOLOR', 'D3DFORMAT', 'D3DPOOL',
    'D3DMULTISAMPLE_TYPE', 'D3DTEXTUREFILTERTYPE', 'D3DSAMPLERSTATETYPE',
    'D3DTEXTURESTAGESTATETYPE', 'D3DQUERYTYPE', 'D3DSTATEBLOCKTYPE', 'D3DBACKBUFFER_TYPE'))
FLOATS = frozenset(('float', 'FLOAT'))
FLOAT_METHODS = frozenset(('SetNPatchMode',))

# Parameter kinds
INTEGER, FLOAT, COM_OUT = 'Integer', 'Float', 'Out'


class Invalid(Exception):
    pass


def require(condition, message):
    if not condition:
        raise Invalid(message)


def read(path):
    with open(path, encoding='latin-1') as file:
        text = file.read()
    return re.sub(r'/\*.*?\*/|//[^\n]*', ' ', text, flags=re.S)


def split(parameters):
    return [p.strip() for p in parameters.split(',')] if parameters.strip() else []


def kind_of(parameter, named, where):
    """The kind of a C parameter, which may end with a name if `named`."""
    tokens = [t for t in re.findall(r'\w+|\S', parameter) if t != 'struct']
    if named and len(tokens) > 1 and re.fullmatch(r'(?!(?:const|CONST)$)[A-Za-z_]\w*', tokens[-1]):
        tokens.pop()
    if '*' in tokens:
        pointer = ' '.join(t for t in tokens if t not in ('const', 'CONST'))
        require(re.fullmatch(r'[A-Za-z_]\w*( \*)+', pointer),
                f'{where}: cannot parse parameter: {parameter!r}')
        return COM_OUT if re.fullmatch(r'IDirect3D\w+ \* \*', ' '.join(tokens)) else INTEGER
    require(len(tokens) == 1 and tokens[0] in INTEGERS | FLOATS,
            f'{where}: unsupported by-value parameter: {parameter!r}')
    return FLOAT if tokens[0] in FLOATS else INTEGER


def sdk_methods(text):
    """name -> (slot, result type, parameters without self), in slot order"""
    blocks = re.findall(
        r'#\s*define\s+INTERFACE\s+' + INTERFACE + r'\s+DECLARE_INTERFACE_\s*\(\s*' + INTERFACE +
        r'\s*,\s*IUnknown\s*\)\s*\{(.*?)\}\s*;', text, flags=re.S)
    require(len(blocks) == 1, f'SDK: expected one {INTERFACE} declaration, found {len(blocks)}')
    body = blocks[0]
    found = re.findall(
        r'\bSTDMETHOD(?:_\s*\(\s*([^,()]+?)\s*,\s*(\w+)\s*\)|\s*\(\s*(\w+)\s*\))'
        r'\s*\(\s*(THIS_?)(?!\w)([^()]*)\)\s*PURE\s*;', body, flags=re.S)
    declared = len(re.findall(r'\bSTDMETHOD_?(?!\w)', body))
    require(len(found) == declared, f'SDK: parsed {len(found)} of {declared} {INTERFACE} methods')
    require(len(found) == METHOD_COUNT,
            f'SDK: expected {METHOD_COUNT} {INTERFACE} methods, found {len(found)}')
    methods = {}
    for slot, (result, typed, plain, this, rest) in enumerate(found):
        name = typed or plain
        require(name not in methods, f'SDK: duplicate method {name}')
        parameters = split(rest)
        require((this == 'THIS_') == bool(parameters), f'SDK: {name}: malformed parameter list')
        methods[name] = (slot, result or 'HRESULT', parameters)
    for name, slot in KNOWN_SLOTS.items():
        require(name in methods and methods[name][0] == slot, f'SDK: {name} is not in slot {slot}')
    return methods


def production_methods(text):
    """name -> parameter types without self"""
    found = re.findall(r'^[ \t]*X\([ \t]*(\w+)[ \t]*(?:,([^()\n]*))?\)[ \t]*\\?[ \t]*$', text, flags=re.M)
    listed = len(re.findall(r'^[ \t]*X[ \t]*\(', text, flags=re.M))
    require(found and len(found) == listed, f'unsupported.h: parsed {len(found)} of {listed} entries')
    methods = {}
    for name, types in found:
        require(name not in methods, f'unsupported.h: duplicate method {name}')
        methods[name] = split(types)
    return methods


def select(production, sdk):
    """(slot, name, parameter kinds) of each method to reject, in slot order"""
    missing = sorted(IMPLEMENTED - production.keys())
    require(not missing, f'unsupported.h: no entry for {", ".join(missing)}')
    selected = []
    for name, types in production.items():
        if name in IMPLEMENTED:
            continue
        require(name in sdk, f'SDK: no method {name}')
        slot, result, parameters = sdk[name]
        require(result == 'HRESULT', f'SDK: {name} returns {result}, not HRESULT')
        kinds = tuple(kind_of(p, True, f'SDK: {name}') for p in parameters)
        require(len(types) == len(kinds),
                f'{name}: {len(types) + 1} parameters in unsupported.h, {len(kinds) + 1} in the SDK, with self')
        require(tuple(kind_of(t, False, f'unsupported.h: {name}') for t in types) == kinds,
                f'{name}: parameter types differ between unsupported.h and the SDK')
        require(FLOAT not in kinds or name in FLOAT_METHODS, f'{name}: unexpected float parameter')
        selected.append((slot, name, kinds))
    return sorted(selected)


def function_name(kinds):
    """Unique for each signature: the parameter count with self, then the special positions."""
    special = ''.join(f'{kind}{i}' for i, kind in enumerate(kinds, 1) if kind != INTEGER)
    return f'reject{len(kinds) + 1}{special}'


def generate(selected):
    lines = [
        '/// Generated by reject.py from unsupported.h and the SDK. Do not edit.',
        '/// IDirect3DDevice9 methods that this environment does not support. Each fails with',
        '/// D3DERR_NOTAVAILABLE, clears the COM interface it would have returned, and does nothing else.',
        '/// Methods with the same signature share a function: its name has the number of parameters,',
        '/// with self, and the positions of float and COM output parameters.',
        'module NtRejections',
        '',
        'open NtSurfaces',
        '']
    for kinds in sorted({kinds for _, _, kinds in selected}, key=lambda k: (len(k), function_name(k))):
        parameters = ''.join(
            f' (a{i}: {"float32" if kind == FLOAT else "int64"})' for i, kind in enumerate(kinds, 1))
        lines += ['[<NativeCallable>]', f'let {function_name(kinds)} (self: int64){parameters} : int64 =']
        lines += [f'    if a{i} <> 0L then D3d9.ptrWrite64 a{i} 0L'
                  for i, kind in enumerate(kinds, 1) if kind == COM_OUT]
        lines += ['    int64 D3d9.NotAvailable', '']
    lines += [
        '/// Write the slots of these methods, and no others, in the vtable at `device`.',
        'let install (device: int64) : unit =']
    lines += [
        f'    D3d9.ptrWrite64 (device + {slot}L * 8L) (int64 (nativeFunctionPointer {function_name(kinds)})) // {name}'
        for slot, name, kinds in selected]
    return '\n'.join(lines) + '\n'


def main(arguments):
    if len(arguments) != 3:
        sys.exit('usage: python3 -B reject.py UNSUPPORTED_H D3D9_H OUTPUT')
    unsupported, sdk, output = arguments
    temporary = output + '.tmp'
    try:
        text = generate(select(production_methods(read(unsupported)), sdk_methods(read(sdk))))
        with open(temporary, 'w', encoding='ascii', newline='\n') as file:
            file.write(text)
        os.replace(temporary, output)
    except (Invalid, OSError) as error:
        sys.exit(f'reject.py: {error}')


if __name__ == '__main__':
    main(sys.argv[1:])
