"""Exercise the real project editor, Podman bridge and ring-3 executable."""
import re
import subprocess
import time

from desktop_session import Desktop, main


class Project(Desktop):
    def press(self, *keys):
        for key in keys:
            self.key(key, True)
            self.key(key, False)

    def output_text(self, pattern):
        end = min(self.deadline, time.monotonic() + 8)
        text = ''
        while time.monotonic() < end:
            self.update()
            self.shot('project')
            text = subprocess.check_output(['tesseract', 'project.ppm', 'stdout'], text=True)
            if re.search(pattern, text, re.I | re.S):
                return
        raise RuntimeError(f'editor did not display {pattern!r}: {text}')

    def run(self, code):
        start = self.update()
        self.press('f5')
        artifact = self.wait(r'system-linux bridge reply seq=\d+ ok=1 bytes=\d{4,}', start, 50)
        self.wait(r'\[PAL-PROBE\] parsed ELF entry=', artifact.end(), 5)
        self.output_text(rf'built\s+development-c\s+app.elf\s+\d+.*Exited with code {code}\b')
        print(f'PASS: editor built app.elf and ran it with exit status {code}')

    def exercise(self):
        self.wait(r'name=development cpu=')
        self.wait(r'guest viewport \d+ \d+ 800 540')
        self.run(42)
        self.wait(r'Loaded image: localhost/rbt-posix-sdk:system-linux-v1')
        self.wait(r'System Linux port 5002 CONNECTED')
        # Turn 6 * 7 into 6 * x. A failed build must not rerun the previous ELF.
        start = self.update()
        self.press('down', 'end', 'left', 'backspace', 'x', 'f5')
        self.wait(r'system-linux bridge reply seq=\d+ ok=0', start, 15)
        self.output_text(r'error:.*undeclared')
        if 'parsed ELF entry=' in self.log[start:]:
            raise RuntimeError('ran a stale ELF after compiler failure')
        self.press('backspace', '8')
        self.run(48)


if __name__ == '__main__':
    main(Project)
