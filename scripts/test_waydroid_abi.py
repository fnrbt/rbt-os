#!/usr/bin/env python3
"""Build, sign and offline-verify the Android ABI probe APKs on x86_64 Linux.

Usage: test_waydroid_abi.py [--stage-app] NEWDIR
Writes NEWDIR/{arm64,dual}/app.apk. --stage-app also copies the repository's
app, rbt.rc and waydroid.prop beside each APK, so that NEWDIR/arm64 or NEWDIR/dual
can be passed as --app-dir to waydroid_initrd.sh.

On Android, app launches org.rbt.abi/.MainActivity. Click the center twice, then
compare the RbtAbi log results for challenges 17 and 29 with the CPU results.

Environment, with path suffixes and Ubuntu Noble packages:
  ANDROID_JAR    usr/share/java/com.android.android-23.jar  (libandroid-23-java)
  DX_JAR         usr/share/java/com.android.dx.jar          (dalvik-exchange)
  APKSIGNER_JAR  usr/share/java/apksigner.jar               (apksigner)
  ARM64_SYSROOT  usr/aarch64-linux-gnu  (libc6-arm64-cross, libc6-dev-arm64-cross)
PATH: java, javac (JDK 8-19, for -source 7), aapt, dexdump, clang, ld.lld,
openssl, qemu-aarch64, readelf.
"""

import argparse
import hashlib
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import zipfile

GUEST = Path(__file__).resolve().parent.parent / "user/android-guest"
SOURCE = GUEST / "tests/abi"
APP_FILES = {"app": 0o555, "rbt.rc": 0o444, "waydroid.prop": 0o444}
PACKAGE = "org.rbt.abi"
CLASS = "Lorg/rbt/abi/MainActivity;"
EXPORT = "Java_org_rbt_abi_MainActivity_compute"
LIBRARY = "librbtprobe.so"
ABIS = {  # Android ABI: (clang architecture, readelf machine)
    "arm64-v8a": ("aarch64", "AArch64"),
    "x86_64": ("x86_64", "Advanced Micro Devices X86-64"),
}
VARIANTS = {"arm64": ("arm64-v8a",), "dual": ("arm64-v8a", "x86_64")}


def require(condition, message):
    if not condition:
        raise SystemExit(f"FAIL: {message}")


class Builder:
    def __init__(self, work):
        self.work = work
        self.env = {**os.environ, "TMPDIR": str(work), "LC_ALL": "C"}
        paths = {}
        for name in ("ANDROID_JAR", "DX_JAR", "APKSIGNER_JAR", "ARM64_SYSROOT"):
            require(os.environ.get(name), f"{name} is not set")
            paths[name] = Path(os.environ[name]).absolute()
            require(paths[name].exists(), f"{name} does not exist: {paths[name]}")
        self.android_jar = paths["ANDROID_JAR"]
        self.sysroot = paths["ARM64_SYSROOT"]
        # Without these flags the JVM writes to /tmp.
        java = ["java", "-XX:-UsePerfData", f"-Djava.io.tmpdir={work}"]
        self.dx = [*java, "-cp", paths["DX_JAR"], "com.android.dx.command.Main"]
        self.apksigner = [*java, "-jar", paths["APKSIGNER_JAR"]]
        self.key = work / "key.pk8"
        self.cert = work / "cert.der"

    def run(self, *command, env=None):
        return subprocess.run(
            [str(arg) for arg in command], check=True, cwd=self.work,
            env=env or self.env, stdout=subprocess.PIPE, text=True,
        ).stdout

    def build_manifest(self):
        base = self.work / "base.apk"
        self.run("aapt", "package", "-M", SOURCE / "AndroidManifest.xml",
                 "-I", self.android_jar, "-F", base)
        with zipfile.ZipFile(base) as apk:
            require(apk.namelist() == ["AndroidManifest.xml"], "unexpected aapt output")
            return base, apk.read("AndroidManifest.xml")

    def build_dex(self):
        classes = self.work / "classes"
        classes.mkdir()
        self.run("javac", "-J-XX:-UsePerfData", f"-J-Djava.io.tmpdir={self.work}",
                 "-source", "7", "-target", "7", "-Xlint:-options",
                 "-bootclasspath", self.android_jar, "-d", classes,
                 SOURCE / "MainActivity.java")
        dex = self.work / "classes.dex"
        self.run(*self.dx, "--dex", f"--output={dex}", classes)
        return dex.read_bytes()

    def build_library(self, abi):
        output = self.work / f"{abi}.so"
        self.run("clang", f"--target={ABIS[abi][0]}-linux-android24", "-fuse-ld=lld",
                 "-std=c11", "-Wall", "-Wextra", "-Werror", "-O2", "-fPIC", "-shared",
                 "-ffreestanding", "-nostdlib", "-fvisibility=hidden",
                 "-fno-stack-protector",
                 f"-Wl,-soname,{LIBRARY},-z,max-page-size=16384,--no-undefined",
                 SOURCE / "probe.c", "-o", output)
        return output.read_bytes()

    def create_key(self):
        pem = self.work / "key.pem"
        self.run("openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-sha256",
                 "-days", "3650", "-subj", "/CN=RBT ABI transient test",
                 "-keyout", pem, "-outform", "DER", "-out", self.cert)
        self.run("openssl", "pkcs8", "-topk8", "-nocrypt", "-in", pem,
                 "-outform", "DER", "-out", self.key)

    def package(self, variant, base, additions):
        unsigned = self.work / f"{variant}-unsigned.apk"
        signed = self.work / f"{variant}.apk"
        shutil.copyfile(base, unsigned)
        with zipfile.ZipFile(unsigned, "a", zipfile.ZIP_DEFLATED) as apk:
            for name, data in additions.items():
                apk.writestr(name, data)
        self.run(*self.apksigner, "sign", "--key", self.key, "--cert", self.cert,
                 "--v1-signing-enabled", "false", "--v4-signing-enabled", "false",
                 "--out", signed, unsigned)
        return signed

    def verify_apk(self, apk_path, expected, abis):
        report = self.run(*self.apksigner, "verify", "--verbose", "--print-certs", apk_path)
        require(re.search(r"^Verified using v2 scheme .*: true$", report, re.M),
                "APK has no valid v2 signature")
        fingerprints = set(re.findall(r"certificate SHA-256 digest: ([0-9a-f]{64})", report))
        require(fingerprints == {hashlib.sha256(self.cert.read_bytes()).hexdigest()},
                "APK signer is not the generated certificate")

        with zipfile.ZipFile(apk_path) as apk:
            require(sorted(apk.namelist()) == sorted(expected),
                    f"unexpected APK entries: {apk.namelist()}")
            for name, data in expected.items():
                require(apk.read(name) == data, f"{name} differs from the built artifact")

        badging = self.run("aapt", "dump", "badging", apk_path)
        for line in (f"package: name='{PACKAGE}' versionCode='1'", "sdkVersion:'24'",
                     "targetSdkVersion:'33'",
                     f"launchable-activity: name='{PACKAGE}.MainActivity'"):
            require(re.search("^" + re.escape(line), badging, re.M), f"badging lacks {line}")
        require("uses-permission" not in badging, "APK requests permissions")
        native = re.search(r"^native-code:(.*)$", badging, re.M)
        require(native and set(re.findall(r"'([^']+)'", native[1])) == set(abis),
                "badging reports the wrong native ABIs")

    def verify_dex(self, dex):
        dump = self.run("dexdump", "-d", dex)
        for pattern, what in (
            (rf"Class descriptor\s*: '{re.escape(CLASS)}'", "activity class"),
            (r"name\s*: 'compute'\s+type\s*: '\(I\)I'\s+access\s*: 0x[0-9a-f]+ "
             r"\([A-Z ]*STATIC NATIVE\)", "static native compute(int)"),
            (rf"invoke-static.*{re.escape(CLASS)}\.compute:\(I\)I", "call to compute(int)"),
        ):
            require(re.search(pattern, dump), f"classes.dex lacks {what}")

    def verify_library(self, abi, library):
        header = self.run("readelf", "-h", library)
        require(re.search(rf"Machine:\s+{re.escape(ABIS[abi][1])}$", header, re.M),
                f"{abi} library has the wrong ELF machine")
        dynamic = self.run("readelf", "-W", "-d", library)
        require("(NEEDED)" not in dynamic, f"{abi} library has dependencies")
        require("(INIT" not in dynamic, f"{abi} library has constructors")
        rows = [line.split() for line in
                self.run("readelf", "-W", "--dyn-syms", library).splitlines()]
        symbols = [(row[3], row[6] != "UND", row[7]) for row in rows
                   if len(row) == 8 and re.fullmatch(r"\d+:", row[0])]
        require(symbols == [("FUNC", True, EXPORT)],
                f"{abi} library has unexpected dynamic symbols: {symbols}")

    def execute(self, abi, library):
        """Run check.c against this exact library, natively or in user-mode QEMU."""
        check = library.with_name("check")
        origin = "-Wl,-rpath,$ORIGIN"
        if abi == "x86_64":
            self.run("clang", "-fuse-ld=lld", "-O2", SOURCE / "check.c", library,
                     origin, "-o", check)
            # LD_LIBRARY_PATH would take precedence over $ORIGIN.
            env = {name: value for name, value in self.env.items()
                   if name not in ("LD_LIBRARY_PATH", "LD_PRELOAD")}
            return self.run(check, env=env)
        lib = self.sysroot / "lib"
        self.run("clang", "--target=aarch64-linux-gnu", "-fuse-ld=lld", "-O2", "-fPIE",
                 "-fno-stack-protector", "-nostdlib", "-pie", lib / "Scrt1.o",
                 SOURCE / "check.c", library, lib / "libc.so.6", origin, "-o", check)
        # QEMU itself keeps the tool environment; only its guest loses the overrides.
        return self.run("qemu-aarch64", "-U", "LD_LIBRARY_PATH", "-U", "LD_PRELOAD",
                        "-L", self.sysroot, check)


def build_and_verify(output, work):
    builder = Builder(work)
    base, manifest = builder.build_manifest()
    dex = builder.build_dex()
    libraries = {abi: builder.build_library(abi) for abi in ABIS}
    builder.create_key()

    signed = {}
    for variant, abis in VARIANTS.items():
        additions = {"classes.dex": dex}
        additions.update({f"lib/{abi}/{LIBRARY}": libraries[abi] for abi in abis})
        signed[variant] = builder.package(variant, base, additions)
        builder.verify_apk(signed[variant], {"AndroidManifest.xml": manifest, **additions}, abis)

    # The dual APK holds every artifact, already proven identical in the arm64 APK.
    extracted = work / "extracted"
    with zipfile.ZipFile(signed["dual"]) as apk:
        apk.extractall(extracted)
    builder.verify_dex(extracted / "classes.dex")
    results = ""
    for abi in ABIS:
        library = extracted / "lib" / abi / LIBRARY
        builder.verify_library(abi, library)
        results += builder.execute(abi, library)

    print("CPU results from the signed libraries (arm64-v8a under qemu-aarch64):")
    print(results, end="")
    print("Verified: v2 signature and signer, exact entries and bytes, badging, "
          "dex native call, ELF machine/export/no dependencies")
    # verify_apk matched every APK's signer to this certificate.
    print(f"signer certificate sha256 {hashlib.sha256(builder.cert.read_bytes()).hexdigest()}")
    for variant, apk in signed.items():
        destination = output / variant / "app.apk"
        destination.parent.mkdir()
        apk.chmod(0o444)
        apk.rename(destination)
        print(f"sha256 {hashlib.sha256(destination.read_bytes()).hexdigest()}  {destination}")
    print("Offline packaging and CPU checks only: this is NOT proof of running on Android.")


def stage_app(output):
    """Copy the fixed appliance files beside each APK; nothing here is executed."""
    sources = [GUEST / "app" / name for name in APP_FILES]
    for source in sources:
        # GUEST is already resolved, so any difference is a symlink below it.
        require(source.resolve() == source and source.is_file(),
                f"not a plain file: {source}")
    for variant in VARIANTS:
        for source in sources:
            destination = output / variant / source.name
            shutil.copyfile(source, destination)
            destination.chmod(APP_FILES[source.name])
        print(f"staged --app-dir {output / variant}")


def main():
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("output", type=Path, metavar="NEWDIR", help="directory to create")
    parser.add_argument("--stage-app", action="store_true",
                        help="copy app, rbt.rc and waydroid.prop beside each APK")
    args = parser.parse_args()
    output = args.output.resolve()

    os.umask(0o077)
    # Unwind on termination too, so the private key is always deleted.
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))
    try:
        output.mkdir()
    except OSError as error:
        parser.error(f"cannot create output directory: {error}")
    try:
        with tempfile.TemporaryDirectory(prefix=".build-", dir=output) as work:
            build_and_verify(output, Path(work))
    except subprocess.CalledProcessError as error:
        print(error.stdout or "", end="", file=sys.stderr)
        raise SystemExit(f"FAIL: {error}") from None
    if args.stage_app:  # The build directory and private key are gone by now.
        stage_app(output)


if __name__ == "__main__":
    main()
