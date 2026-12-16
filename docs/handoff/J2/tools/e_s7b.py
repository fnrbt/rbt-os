R = [
("let intelBufCpu (idx: int) = if idx = 0 then intelFbCpu0 else intelFbCpu1\n",
 "let intelBufCpuK (idx: int) : KPtr = if idx = 0 then intelFbCpu0 else intelFbCpu1\n"
 "// int32-port: raw form kept only for ap.fs's panic painter (RB7); goes when ap.fs ports.\n"
 "let intelBufCpu (idx: int) = int (int64 (intelBufCpuK idx))\n"),
]
