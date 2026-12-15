; ModuleID = 'lds_demo'
target triple = "amdgcn-amd-amdhsa"

; Per-lane round-trip through LDS: c[tid] = a[tid] + a[tid].
; Each lane writes its a-value into LDS[tid], the wave barriers, then each
; lane loads LDS[tid] back. Functionally equivalent to "no LDS", but
; structurally exercises ds_write_b32 / s_barrier / ds_read_b32 — the
; pieces M4 needs.

@s = external addrspace(3) global [64 x i32]

define amdgpu_kernel void @lds_demo(ptr addrspace(1) %a, ptr addrspace(1) %c) {
entry:
  %tid = call i32 @llvm.amdgcn.workitem.id.x()
  %ai  = getelementptr i32, ptr addrspace(1) %a, i32 %tid
  %av  = load i32, ptr addrspace(1) %ai, align 4
  %si  = getelementptr [64 x i32], ptr addrspace(3) @s, i32 0, i32 %tid
  store i32 %av, ptr addrspace(3) %si, align 4
  call void @llvm.amdgcn.s.barrier()
  %lv  = load i32, ptr addrspace(3) %si, align 4
  %dbl = add i32 %lv, %lv
  %ci  = getelementptr i32, ptr addrspace(1) %c, i32 %tid
  store i32 %dbl, ptr addrspace(1) %ci, align 4
  ret void
}

declare i32 @llvm.amdgcn.workitem.id.x()
declare void @llvm.amdgcn.s.barrier()
