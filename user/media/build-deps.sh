#!/usr/bin/env bash
# Sourced by build.sh. Run all probes against the target sysroot. In
# particular, host headers or pkg-config files must not enable Linux APIs.
source_tree() {
    local dir=$1 url=$2 hash=$3 strip=${4:-1}
    local archive=$cache/archives/${url##*/}
    if [[ ! -f $archive ]]; then
        curl -fsSL "$url" -o "$archive.part"
        echo "$hash  $archive.part" | sha256sum -c -
        mv "$archive.part" "$archive"
    else
        echo "$hash  $archive" | sha256sum -c -
    fi
    mkdir -p "src/$dir"
    tar xf "$archive" -C "src/$dir" --strip-components="$strip"
}

build_deps() {
    local ubuntu=https://archive.ubuntu.com/ubuntu/pool/main
    source_tree musl https://deb.debian.org/debian/pool/main/m/musl/musl_1.2.5.orig.tar.gz \
        a9a118bbe84d8764da0ea0d28b3ab3fae8477fc7e4085d90102b8596fc7c75e4
    source_tree zlib "$ubuntu/z/zlib/zlib_1.3.dfsg+really1.3.2.orig.tar.gz" \
        7b6903eb019983987b7112eccf90f1703f1c6c0e0cede36564bf611d19ca579d
    source_tree aom "$ubuntu/a/aom/aom_3.14.1.orig.tar.xz" \
        4ef9882eda023582499511b845f4d4368a34c9886f545a7eea4ca20799d3c161 0
    source_tree ffmpeg https://ffmpeg.org/releases/ffmpeg-8.0.1.tar.xz \
        05ee0b03119b45c0bdb4df654b96802e909e0a752f72e4fe3794f487229e5a41

    bash "$here/../libc/build.sh" "$PWD/src/musl" "$root" "${flags[@]}"
    (
        cd src/zlib
        clang "${flags[@]}" -O2 -c adler32.c crc32.c inflate.c inffast.c inftrees.c zutil.c uncompr.c
        ar rcs "$root/lib/libz.a" *.o
        cp zlib.h zconf.h "$root/include/"
    )
    # libaom prints two film-grain errors unconditionally, even for a
    # freestanding target. Retain their error returns, not console I/O.
    sed -i -e '/^ *fprintf($/,/"not supported!");$/d' \
           -e '/fprintf(stderr, "Film grain error:/d' src/aom/av1/decoder/grain_synthesis.c
    cmake -S src/aom -B aom -DCMAKE_INSTALL_PREFIX="$root" -DCMAKE_INSTALL_LIBDIR=lib \
        -DCMAKE_SYSTEM_NAME=Generic -DCMAKE_SYSTEM_PROCESSOR=x86_64 \
        -DCMAKE_TRY_COMPILE_TARGET_TYPE=STATIC_LIBRARY -DCMAKE_BUILD_TYPE=Release \
        -DCMAKE_C_COMPILER=clang -DCMAKE_CXX_COMPILER=clang++ \
        -DCMAKE_C_FLAGS="${flags[*]}" -DCMAKE_CXX_FLAGS="${flags[*]}" \
        -DAOM_TARGET_CPU=generic -DCONFIG_AV1_ENCODER=0 -DCONFIG_MULTITHREAD=0 \
        -DCONFIG_RUNTIME_CPU_DETECT=0 -DENABLE_DOCS=0 -DENABLE_EXAMPLES=0 \
        -DENABLE_TOOLS=0 -DENABLE_TESTS=0
    cmake --build aom --parallel "${JOBS:-2}" --target install
    build_ffmpeg
}

prune_ffmpeg() {
    # Workers have no terminal. Use FFmpeg's supported NULL callback from
    # startup so dead stripping removes its stderr/colour detection backend.
    sed -i 's/^    av_log_default_callback;$/    NULL;/' src/ffmpeg/libavutil/log.c
    # Generic AVOption parsing otherwise pulls in /dev/urandom, process
    # clocks and local timezone handling. Decode uses durations, not dates.
    sed -i -e '/int rgba = av_get_random_seed();/,/rgba_color\[3\] = rgba;/c\        return AVERROR(ENOSYS);' \
           -e '/^    \*timeval = INT64_MIN;$/a\    if (!duration) return AVERROR(ENOSYS);' \
           src/ffmpeg/libavutil/parseutils.c
    # The image pipe demuxers share a reader with file sequences, including
    # a stat() path for the file-only ts_from_file option.
    sed -i '/^    if (s->ts_from_file) {$/,/^    } else if (!s->is_pipe) {$/c\    if (!s->is_pipe) {' \
        src/ffmpeg/libavformat/img2dec.c
}

build_ffmpeg() {
    prune_ffmpeg
    mkdir -p ff
    cd ff
    export PKG_CONFIG_LIBDIR=$root/lib/pkgconfig PKG_CONFIG_PATH=
    ../src/ffmpeg/configure --prefix="$root" --target-os=none --arch=x86_64 \
        --enable-cross-compile --cc=clang --ld=clang --ar=ar --ranlib=ranlib --nm=nm \
        --pkg-config=pkg-config --extra-cflags="${flags[*]}" \
        --extra-ldflags="--target=x86_64-linux-musl --sysroot=$root -fuse-ld=lld -nostdlib -static -Wl,-e,main,--gc-sections -L$root/lib" \
        --extra-libs=-lc --disable-everything --disable-autodetect \
        --disable-programs --disable-doc --disable-debug --disable-network \
        --disable-avfilter --disable-avdevice --disable-pthreads --disable-w32threads \
        --disable-os2threads --disable-asm --disable-runtime-cpudetect --disable-symver \
        --disable-shared --enable-static --enable-pic --enable-libaom --enable-zlib \
        --enable-demuxer=mov,matroska,image_png_pipe,image_jpeg_pipe,image_webp_pipe,image_bmp_pipe,gif,ogg,wav,flac,mp3,aac,mpegts \
        --enable-decoder=libaom_av1,vp8,vp9,h264,hevc,aac,vorbis,opus,mp3,mp3float,flac,pcm_s16le,pcm_f32le,png,mjpeg,webp,bmp,gif \
        --enable-parser=av1,vp8,vp9,h264,hevc,aac,aac_latm,vorbis,opus,mpegaudio,flac,png,mjpeg,webp,bmp,gif
    make -j"${JOBS:-2}" install-libs install-headers
}
