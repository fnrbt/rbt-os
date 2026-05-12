; ModuleID = 'saxpy_f32'
target triple = "amdgcn-amd-amdhsa"

define amdgpu_kernel void @saxpy_f32(float %a, ptr addrspace(1) %x, ptr addrspace(1) %y) {
entry:
  %tid = call i32 @llvm.amdgcn.workitem.id.x()
  %xi  = getelementptr float, ptr addrspace(1) %x, i32 %tid
  %yi  = getelementptr float, ptr addrspace(1) %y, i32 %tid
  %xv  = load float, ptr addrspace(1) %xi, align 4
  %yv  = load float, ptr addrspace(1) %yi, align 4
  %mul = fmul float %a, %xv
  %sum = fadd float %mul, %yv
  store float %sum, ptr addrspace(1) %yi, align 4
  ret void
}

declare i32 @llvm.amdgcn.workitem.id.x()
