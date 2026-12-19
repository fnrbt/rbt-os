"""Released compile slots must not reserve memory for a still-running VM."""
import fcntl
import os
from pathlib import Path
import runpy
import tempfile

os.environ['B_PE_PAR'] = '3'
running = runpy.run_path('tools/build/b')['_pe_running']
with tempfile.TemporaryDirectory(dir=os.environ['B_STORE']) as tmp:
    d = Path(tmp)
    pid = os.getpid()
    (d / 'pe-par.0').write_text(f'{pid} 7168 old EFI\n')
    with (d / 'pe-par.1').open('w+') as fresh, (d / 'pe-par.2').open('w+') as mine:
        for f in (fresh, mine):
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
        mine.write(f'{pid} 4096 own EFI\n')
        mine.flush()
        assert not list(running(d, 2))  # acquired but not yet published
        fresh.write(f'{pid} 6144 live EFI\n')
        fresh.flush()
        assert list(running(d, 2)) == [(pid, 6144, 'live EFI')]
        assert len(list(running(d))) == 2
    assert not list(running(d))
print('PASS: only held and published EFI reservations count')
