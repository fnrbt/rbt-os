# Sourced by build-client.sh from user/win, before its work directory is removed.
# Runs pipeline.c natively against the engine's own objects and checks the frames
# it presents on the software renderer. Any failure fails the build.
#
# Uses work; d3dcc, the engine's C compiler command; and engine_objects, every
# object of d3d9.dll except rbt_submit_desktop's. Only that object and the import
# libraries differ from production.
#
# With D3D9_NATIVE_SOURCE, an absolute path, that file supplies PipelineTest instead
# and the frames go unchecked to "$out/frames". D3D9_NATIVE_OBJECTS may then name a
# directory whose *.obj files are linked with it. See scripts/d3d_diff/capture.sh.
(
    if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
        echo 'native.sh: the D3D9 pipeline test needs native x86-64 Linux' >&2
        exit 1
    fi
    tests=d3d9/tests
    native=$work/native
    mkdir "$native"
    dll=(lld-link /machine:x64 /subsystem:windows /nodefaultlib /dll /noentry /fixed /nxcompat /timestamp:0)

    extra_objects=()
    if [[ -n ${D3D9_NATIVE_SOURCE:-} && -n ${D3D9_NATIVE_OBJECTS:-} ]]; then
        shopt -s nullglob
        extra_objects=("$D3D9_NATIVE_OBJECTS"/*.obj)
        shopt -u nullglob
    fi

    "${d3dcc[@]}" -DPIPELINE_NATIVE -c "${D3D9_NATIVE_SOURCE:-$tests/pipeline.c}" -o "$native/pipeline.obj"
    for unit in host submit; do
        "${d3dcc[@]}" -c "$tests/native-$unit.c" -o "$native/$unit.obj"
    done
    clang -O2 -Wall -Wextra -Werror "$tests/native-run.c" -o "$native/run"

    # The two images import each other. An engine import that native-host.def
    # lacks fails to link here, by name.
    llvm-dlltool -m i386:x86-64 -D host.dll -d "$tests/native-host.def" -l "$native/host.lib"
    "${dll[@]}" /base:0x180000000 /def:d3d9/d3d9.def /out:"$native/d3d9.dll" /implib:"$native/d3d9.lib" \
        "${engine_objects[@]}" "$native/submit.obj" "$native/host.lib"
    "${dll[@]}" /base:0x190000000 /def:"$tests/native-host.def" /out:"$native/host.dll" \
        /implib:"$native/host-unused.lib" "$native/pipeline.obj" "${extra_objects[@]}" \
        "$native/host.obj" "$native/d3d9.lib"
    python3 -s -B "$tests/native-image.py" "$native/host.dll" "$native/d3d9.dll" "$native/image"

    status=0
    timeout 60 "$native/run" "$native/image" > "$native/frames" || status=$?
    if [[ $status != 0 ]]; then
        echo "native.sh: pipeline test exited with $status (124 timeout, 139 memory fault, 159 forbidden system call)" >&2
        exit 1
    fi
    if [[ -n ${D3D9_NATIVE_SOURCE:-} ]]; then
        cp "$native/frames" "$out/frames"
    else
        dotnet fsi --quiet --nologo "$tests/replay.fsx" "$native/frames"
    fi
)
