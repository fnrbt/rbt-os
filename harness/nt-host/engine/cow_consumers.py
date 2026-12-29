"""Write package manifests for real programs that use W:, and preflight each one offline.

    python3 -B harness/nt-host/engine/cow_consumers.py CACHE OUTPUT \\
        [--sqlite /path/sqlite3.exe] [--seven /path/7za.exe --asset /path/game.pk3] \\
        [--installer /path/7zipInstall.exe] [--oracle /path/coworacle.exe]

CACHE is the pinned ReactOS module cache, with the client-amd64 tree of an earlier
external desktop build. RBT_ENGINE_CACHE overrides CACHE/engine-amd64, as in
build.sh. Do not run a build on that engine at the same time. OUTPUT must not
exist; it is created with mode 0700. Every program is a local file that you name,
and is copied. Nothing is downloaded, built, installed or launched.

Each step is one manifest, and so one launch of one program:

    sqlite/write.json        create W:\\consumer.db in delete-journal transactions
    sqlite/verify.json       reopen it read-only and check every row
    seven/add.json           archive the asset as W:\\consumer.7z
    seven/test.json          test that archive
    seven/extract.json       restore the asset to W:\\Restored
    seven/asset-test.json    test the restored zip/pk3 on W:
    seven/asset-extract.json extract it to W:\\Asset
    seven/proof.json         with --sqlite, compare the restored asset to the original
    seven-w/seed.json        with --sqlite, copy the asset to W: with SQLite and check it
    seven-w/add.json         archive that copy, W:\\ASSET, as W:\\consumer.7z
    seven-w/STEP.json        test, extract, asset-test and asset-extract, as in seven
    seven-w/proof.json       as in seven, and check that W:\\ASSET is unchanged
    installer/install.json   run the installer with /S /D=W:\\Installed
    oracle/run.json          run coworacle.exe, without arguments

The steps in a directory share one package ID, and so one durable volume. Give
seven and seven-w a fresh disk each. Only seven/add.json, seven-w/seed.json and the
two proof.json steps are granted the asset; the others depend on W: alone. SQLite's
steps exit nonzero on any mismatch, and write.json also if its table exists.

OUTPUT/reports/STEP.json holds each step's own result: "accepted", or "rejected"
with the error. The exit status is 0 only if every step was accepted. A preflight
runs app.py's validation and native.py's desktop split packer, including
_stage_gui, on the cached images. It does not pack the executive, and "accepted"
says nothing about whether the program runs or its data survives.

For --installer, build 7-Zip's official 7zipInstall.c as an x64 GUI program, with
a real 7z payload. The released 7-Zip x64 installer is a PE32 bootstrapper around
x64 files. It can serve as a baseline, but this engine takes only AMD64 PE32+, so
expect a rejection for it, and exit status 1.

To go further, from the repository root, build one catalog per accepted step. A
catalog cannot hold two packages with one ID:

    python3 -B harness/nt-host/engine/catalog.py build CACHE CATALOGS/sqlite-write \\
        OUTPUT/sqlite/write.json
    python3 -B harness/nt-host/engine/catalog.py build CACHE CATALOGS/sqlite-verify \\
        OUTPUT/sqlite/verify.json

Then launch the steps of a directory in the order above, on one app disk that
starts without their files, with a cold boot between them. Launch the package,
not its disposable "Fresh" clone. A step passed only if the serial log has
"Desktop: C:\\ReactOS\\System32\\NAME.exe exited status 00000000". The storage mode
of test_nt_lifecycle.sh is for cowproof.exe and does not drive these packages.
"""

import argparse
from contextlib import chdir, redirect_stdout
import io
import json
import os
from pathlib import Path
import re
import shutil
import sys
from typing import NamedTuple
import zipfile

HERE = Path(__file__).resolve().parent
SMSS = 'base/system/smss/smss.exe'

ROWS = 500
DATABASE = 'W:\\consumer.db'
# The filler makes each row about 1 KB, so the table spans over 100 pages.
VALUE = 'hex(zeroblob(500))||(id*{})'
FIRST, SECOND = VALUE.format(7919), VALUE.format(104729)
# The shell exits nonzero when a statement in an argument fails. SQL has no
# assertion outside triggers, so insert each result into a checked column.
PROOF = 'PRAGMA temp_store=MEMORY; CREATE TEMP TABLE proof(ok INTEGER NOT NULL CHECK(ok));'
WRITE = (f'PRAGMA page_size=4096; PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL; '
         f'BEGIN IMMEDIATE; CREATE TABLE consumer(id INTEGER PRIMARY KEY, value TEXT NOT NULL); '
         f'WITH RECURSIVE n(id) AS (SELECT 1 UNION ALL SELECT id+1 FROM n WHERE id<{ROWS}) '
         f'INSERT INTO consumer SELECT id, {FIRST} FROM n; COMMIT; '
         f'BEGIN IMMEDIATE; UPDATE consumer SET value={SECOND} WHERE id%3=0; COMMIT; '
         f'BEGIN IMMEDIATE; DELETE FROM consumer; ROLLBACK;')
CHECK = (f'INSERT INTO proof SELECT count(*)=1 AND min(integrity_check)=\'ok\' FROM pragma_integrity_check; '
         f'INSERT INTO proof SELECT page_count>100 FROM pragma_page_count; '
         f'INSERT INTO proof SELECT count(*)={ROWS} AND min(id)=1 AND max(id)={ROWS} '
         f'AND sum(value=CASE WHEN id%3=0 THEN {SECOND} ELSE {FIRST} END)={ROWS} FROM consumer; '
         f'INSERT INTO proof SELECT readfile(\'{DATABASE}-journal\') IS NULL;')

ARCHIVE = 'W:\\consumer.7z'
# The characters that app.py rejects in a file name. Without them, a name can
# neither leave its double quotes on a command line nor act as a wildcard.
ILLEGAL = re.compile(r'[\x00-\x1f<>:"/\\|?*]')


class Step(NamedTuple):
    folder: str  # Also the end of the package ID.
    name: str
    exe: Path
    arguments: str
    data: tuple[Path, ...] = ()
    noninteractive: bool = True


def archive_steps(folder, seven, source, name, data=()):
    """Return the 7za.exe steps that archive source, restore it and extract it, all on W:."""
    restored = f'"W:\\Restored\\{name}"'
    return [
        # The asset is already compressed. Bound the encoder's threads and memory.
        Step(folder, 'add', seven, f'a -t7z -mx=1 -mmt=1 -bd -y {ARCHIVE} "{source}"', data),
        Step(folder, 'test', seven, f't -bd -y {ARCHIVE}'),
        Step(folder, 'extract', seven, f'x -bd -y -oW:\\Restored {ARCHIVE}'),
        Step(folder, 'asset-test', seven, f't -tzip -bd -y {restored}'),
        Step(folder, 'asset-extract', seven, f'x -tzip -bd -y -oW:\\Asset {restored}')]


def literal(text):
    """Return text as an SQL string literal."""
    return "'" + text.replace("'", "''") + "'"


def readfile(path):
    """Return SQL that reads a file as a blob, or as NULL if it cannot be opened."""
    return f'readfile({literal(path)})'


def proof_step(folder, name, args, conditions):
    """Return a SQLite step, granted the asset, that fails unless every condition is true."""
    # The proof column rejects NULL too, so a missing file cannot pass.
    checks = ' '.join(f'INSERT INTO proof SELECT {condition};' for condition in conditions)
    return Step(folder, name, args.sqlite, f'-batch -bail :memory: "{PROOF}" "{checks}"', (args.asset,))


def steps(args):
    """Return the selected steps, in launch order within each folder."""
    result = []
    if args.sqlite:
        # The SQL contains no double quote or trailing backslash to escape.
        result += [Step('sqlite', 'write', args.sqlite, f'-batch -bail {DATABASE} "{PROOF}" "{WRITE}" "{CHECK}"'),
                   Step('sqlite', 'verify', args.sqlite, f'-batch -bail -readonly {DATABASE} "{PROOF}" "{CHECK}"')]
    if args.seven:
        name = args.asset.name
        # The boot volume holds data files beside the program, in app.SYSTEM.
        granted, seed = f'C:\\ReactOS\\System32\\{name}', f'W:\\{name}'
        result += archive_steps('seven', args.seven, granted, name, (args.asset,))
        if args.sqlite:
            size = args.asset.stat().st_size
            original, copied, restored = readfile(granted), readfile(seed), readfile(f'W:\\Restored\\{name}')
            present = [f'{original} IS NOT NULL', f'{size}>0 AND length({original})={size}']
            # A 7z archive without any files is only its 32-byte signature header.
            final = [*present, f'length({restored})={size}', f'{restored}={original}',
                     f'length({readfile(ARCHIVE)})>32']
            result.append(proof_step('seven', 'proof', args, final))

            # The same round trip, but 7za.exe reads its source from W: too.
            write = f'writefile({literal(seed)}, {original})={size}'
            result.append(proof_step('seven-w', 'seed', args, [*present, write, f'{copied}={original}']))
            result += archive_steps('seven-w', args.seven, seed, name)
            result.append(proof_step('seven-w', 'proof', args, [*final, f'{copied}={original}']))
    if args.installer:
        # 7zipInstall.c is a GUI program, whether built as x64 or PE32.
        result.append(Step('installer', 'install', args.installer, '/S /D=W:\\Installed', noninteractive=False))
    if args.oracle:
        # Also a GUI program, and native.py allows noninteractive only for console ones.
        result.append(Step('oracle', 'run', args.oracle, '', noninteractive=False))
    return result


def supply(source, folder, limit):
    """Copy a file into the package once, under its own name, and return that name."""
    target = folder / source.name
    if not target.exists():
        size = source.stat().st_size
        if size > limit:
            raise ValueError(f'{source}: {size} bytes exceed the {limit}-byte boot file aperture')
        partial = folder / '.partial'
        shutil.copyfile(source, partial)
        partial.rename(target)
    return source.name


def write_manifest(step, output, limit):
    """Write the step's manifest and return its path."""
    folder = output / step.folder
    folder.mkdir(exist_ok=True)
    manifest = {'id': f'org.rbt.cow-{step.folder}', 'label': f'CowFs {step.folder} {step.name}',
                'exe': supply(step.exe, folder, limit),
                'data': [supply(source, folder, limit) for source in step.data],
                'args': step.arguments, 'noninteractive': step.noninteractive}
    path = folder / f'{step.name}.json'
    path.write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf-8')
    return path


def preflight(native, pack, layout, cache, desktop_out, manifest):
    """Run the desktop split packer on one manifest, or raise its error."""
    import pefile

    os.environ['RBT_NT_PACKAGE'] = str(manifest)
    # As in pack.py, NTDLL is mapped first, below the two trampoline pages.
    pages = {}
    with pefile.PE(str(native.ntdll_path(cache)), fast_load=True) as pe:
        layout(pe, native.NTDLL_BASE, native.BASE + pack.FAST - native.PAGE - native.NTDLL_BASE, pages)
    # This validates the manifest, then calls _stage_gui and projects every image.
    native._pack_gui(cache, cache / 'out', pages, gui_entry=native.BASE + pack.FAST,
                     session_image=desktop_out / SMSS, desktop_out=desktop_out)


def load_engine(cache):
    """Set up build.sh's desktop split environment and import the packer."""
    # native.py reads some settings when it is imported, and app.py rejects others.
    for name in list(os.environ):
        if name.startswith('RBT_NT_') or name in ('NT_CAPDLLS', 'NT_PUZZLES'):
            del os.environ[name]
    engine = Path(os.environ.get('RBT_ENGINE_CACHE') or cache / 'engine-amd64').resolve(strict=True)
    os.environ.update(RBT_NT_SPLIT='1', RBT_NT_DESKTOP_SPLIT='1', RBT_ENGINE_CACHE=str(engine),
                      PATH=f"{cache / 'tools/usr/bin'}:{os.environ.get('PATH', os.defpath)}")
    sys.dont_write_bytecode = True
    sys.path[:0] = [str(HERE), str(HERE.parents[2] / 'user/nt/modules'), str(cache / 'pefile.whl')]
    import app
    from compose import layout
    import native
    import pack

    # Do not blame a package for an incomplete cache.
    desktop_out = engine / 'out'
    inputs = [*native.desktop_providers(cache), native.client_out(cache) / native.CSRSS,
              desktop_out / SMSS, desktop_out / 'rbtlogon.exe',
              *(cache / path for _, path, _ in native.NLS_INPUTS),
              *(cache / 'src/media/fonts' / font for font in native.FONTS)]
    missing = [str(path) for path in inputs if not path.is_file()]
    missing += [tool for tool in ('llvm-objcopy',) if not shutil.which(tool)]
    objcopy = native.desktop_objcopy(cache)
    if not (objcopy.is_file() and os.access(objcopy, os.X_OK)):
        missing.append(str(objcopy))
    if missing:
        raise ValueError(f"incomplete cache or tools: {', '.join(missing)}")
    return app, native, pack, layout, desktop_out


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('cache', type=Path, metavar='CACHE')
    parser.add_argument('output', type=Path, metavar='OUTPUT')
    parser.add_argument('--sqlite', type=Path, metavar='EXE', help='the official Win64 sqlite3.exe')
    parser.add_argument('--seven', type=Path, metavar='EXE', help='the official x64 7za.exe; needs --asset')
    parser.add_argument('--asset', type=Path, metavar='FILE', help='a real game .zip or .pk3; needs --seven')
    parser.add_argument('--installer', type=Path, metavar='EXE', help='7zipInstall.c built as x64, with its 7z payload')
    parser.add_argument('--oracle', type=Path, metavar='EXE', help='coworacle.exe')
    args = parser.parse_args()
    if bool(args.seven) != bool(args.asset):
        parser.error('--seven and --asset require each other')
    if args.asset and (args.asset.suffix.lower() not in ('.zip', '.pk3') or not zipfile.is_zipfile(args.asset)):
        parser.error(f'--asset: not a readable .zip or .pk3 archive: {args.asset}')
    if args.asset and ILLEGAL.search(args.asset.name):
        parser.error(f'--asset: not a Windows file name: {args.asset.name!r}')
    selected = steps(args)
    if not selected:
        parser.error('name at least one program')

    try:
        cache = args.cache.resolve(strict=True)
        app, native, pack, layout, desktop_out = load_engine(cache)
        args.output.mkdir(mode=0o700)
        output = args.output.resolve(strict=True)
        (output / 'reports').mkdir()
    except (ImportError, OSError, ValueError) as error:
        raise SystemExit(f'cow_consumers.py: {error}')

    rejected = 0
    for step in selected:
        name = f'{step.folder}-{step.name}'
        inventory = io.StringIO()
        report = {'step': name, 'source': str(step.exe), 'cache': str(cache), 'engine': str(desktop_out.parent),
                  'preflight': 'rejected', 'error': None, 'runtime': 'not tested'}
        # One package's failure, of any kind, must not hide the others' results.
        try:
            manifest = write_manifest(step, output, app.DATA_MAX)
            report['manifest'] = str(manifest)
            # _pack_gui makes its temporary stage in the current directory.
            with chdir(output), redirect_stdout(inventory):
                preflight(native, pack, layout, cache, desktop_out, manifest)
            report['preflight'] = 'accepted'
        except Exception as error:
            report['error'] = f'{type(error).__name__}: {error}'
            rejected += 1
        report['inventory'] = inventory.getvalue().splitlines()
        (output / 'reports' / f'{name}.json').write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
        print(f"{name}: preflight {report['preflight']}" + (f": {report['error']}" if report['error'] else ''))
    print(f'{len(selected) - rejected} accepted, {rejected} rejected, none launched; see {output / "reports"}')
    return 1 if rejected else 0


if __name__ == '__main__':
    raise SystemExit(main())
