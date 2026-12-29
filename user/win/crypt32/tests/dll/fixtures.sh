#!/usr/bin/env bash
# fixtures.sh OUT: issue two unrelated families of certificates, OUT/a and OUT/b, and check with
# OpenSSL what the other tests expect of them. The private keys are discarded.
#
# Both families use the same names throughout, so only the keys tell them apart. a uses P-256 and
# b RSA. In each: root, ca and leaf are the ordinary chain; bigroot, bigca and bigleaf are too
# large for one service call; expired, wrongusage and tampered replace leaf.
set -euo pipefail
[[ $# == 1 ]] || { echo 'usage: fixtures.sh OUT' >&2; exit 2; }
mkdir -p "$1"
out=$(cd "$1" && pwd)
work=$(mktemp -d "$out/.fixtures.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
cd "$work"

{
    echo '[req]'
    echo 'distinguished_name=dn'
    echo '[dn]'
    ca=$'basicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign,cRLSign\nsubjectKeyIdentifier=hash'
    leaf=$'basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\nsubjectAltName=DNS:www.example.test,IP:192.0.2.7'
    comment=$(printf 'padding.%.0s' {1..700})
    printf '[ca]\n%s\n[bigca]\n%s\nnsComment=%s\n' "$ca" "$ca" "$comment"
    printf '[leaf]\n%s\nextendedKeyUsage=serverAuth\n' "$leaf"
    printf '[bigleaf]\n%s\nextendedKeyUsage=serverAuth\nnsComment=%s\n' "$leaf" "$comment"
    printf '[wrongusage]\n%s\nextendedKeyUsage=codeSigning\n' "$leaf"
} > config

# issue DIR NAME SUBJECT SECTION ISSUER [NOT_BEFORE NOT_AFTER]. A root is its own ISSUER.
issue() {
    local dir=$1 name=$2 subject=$3 section=$4 issuer=$5 first=${6:-20200101000000Z} last=${7:-20491231235959Z}
    local key=(-newkey rsa:2048) by=()
    if [[ $dir == a ]]; then key=(-newkey ec -pkeyopt ec_paramgen_curve:P-256); fi
    if [[ $issuer != "$name" ]]; then by=(-CA "$dir/$issuer.pem" -CAkey "$dir/$issuer.key"); fi
    openssl req -x509 -config config -extensions "$section" "${key[@]}" -noenc -keyout "$dir/$name.key" \
        "${by[@]}" -subj "/O=RBT test/CN=$subject" -sha256 -not_before "$first" -not_after "$last" -out "$dir/$name.pem" 2> "$dir/$name.log" ||
        { cat "$dir/$name.log" >&2; exit 1; }
    openssl x509 -in "$dir/$name.pem" -outform DER -out "$dir/$name.der"
}

family() {
    local dir=$1
    mkdir "$dir"
    issue "$dir" root 'Test Root' ca root
    issue "$dir" bigroot 'Large Root' bigca bigroot 20200101000000Z 20600101000000Z # Needs GeneralizedTime.
    issue "$dir" ca 'Test CA' ca root
    issue "$dir" bigca 'Large CA' bigca bigroot
    issue "$dir" leaf 'Leaf' leaf ca
    issue "$dir" bigleaf 'Large Leaf' bigleaf bigca
    issue "$dir" expired 'Leaf' leaf ca 20200101000000Z 20210101000000Z
    issue "$dir" wrongusage 'Leaf' wrongusage ca
    # Change the last byte, which is in the signature.
    python3 -I - "$dir/leaf.der" "$dir/tampered.der" <<'PY'
import sys
data = bytearray(open(sys.argv[1], 'rb').read())
data[-1] ^= 1
open(sys.argv[2], 'wb').write(data)
PY
    openssl x509 -inform DER -in "$dir/tampered.der" -out "$dir/tampered.pem"
}
family a & a=$!
family b & b=$!
wait "$a"
wait "$b"

# An independent opinion, on an explicit store alone.
verdict() { # DIR_OF_ROOT DIR LEAF CA [HOST]
    local roots=$work/$1.roots host=()
    cat "$1/root.pem" "$1/bigroot.pem" > "$roots"
    if [[ -n ${5:-} ]]; then host=(-purpose sslserver -verify_hostname "$5"); fi
    if openssl verify -no-CAfile -no-CApath -no-CAstore -trusted "$roots" -untrusted "$2/$4.pem" "${host[@]}" \
        "$2/$3.pem" > /dev/null 2>&1; then echo yes; else echo no; fi
}
expect() {
    local want=$1
    shift
    [[ $(verdict "$@") == "$want" ]] || { echo "fixtures.sh: OpenSSL disagrees: expected $want for $*" >&2; exit 1; }
}
for pair in 'a b' 'b a'; do
    read -r own other <<< "$pair"
    expect yes "$own" "$own" leaf ca www.example.test
    expect yes "$own" "$own" bigleaf bigca www.example.test
    expect no "$own" "$own" leaf ca other.example.test
    expect no "$own" "$own" leaf bigca www.example.test
    expect no "$own" "$other" leaf ca www.example.test
    expect no "$own" "$own" expired ca www.example.test
    expect no "$own" "$own" tampered ca www.example.test
    expect no "$own" "$own" wrongusage ca www.example.test
done
for dir in a b; do
    mkdir -p "$out/$dir"
    mv "$dir"/*.der "$out/$dir/"
done
echo "fixtures: OpenSSL agrees with 16 expected verdicts"
