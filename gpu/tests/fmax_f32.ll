; ModuleID = 'fmax_f32'
target triple = "amdgcn-amd-amdhsa"

define amdgpu_kernel void @fmax_f32(ptr addrspace(1) %a, ptr addrspace(1) %b, ptr addrspace(1) %c) {
entry:
  %tid = call i32 @llvm.amdgcn.workitem.id.x()
  %ai  = getelementptr float, ptr addrspace(1) %a, i32 %tid
  %bi  = getelementptr float, ptr addrspace(1) %b, i32 %tid
  %ci  = getelementptr float, ptr addrspace(1) %c, i32 %tid
  %x   = load float, ptr addrspace(1) %ai, align 4
  %y   = load float, ptr addrspace(1) %bi, align 4
  %r   = call float @llvm.maxnum.f32(float %x, float %y)
  store float %r, ptr addrspace(1) %ci, align 4
  ret void
}

declare i32 @llvm.amdgcn.workitem.id.x()
declare float @llvm.maxnum.f32(float, float)
