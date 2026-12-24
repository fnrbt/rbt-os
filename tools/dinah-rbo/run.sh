#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
COMPILER_DIR="$ROOT/.cache/rbt-compiler-dinah/"
CRYPTO_DIR="/home/dave/Dev/rbt-crypto/"
dotnet run --project "$ROOT/tools/dinah-rbo/DinahRbo.fsproj" -c Release \
  -p:RbtCryptoDir="$CRYPTO_DIR" \
  -p:RbtCompilerDir="$COMPILER_DIR" \
  --nologo
