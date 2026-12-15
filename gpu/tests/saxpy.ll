; ModuleID = 'saxpy'
target triple = "amdgcn-amd-amdhsa"

; y[i] = a * x[i] + y[i], but kept in integer form so we don't pull in fp
; codegen yet. This stresses an additional v_mul_u32_u24 + v_add_u32 sequence
; that vadd.ll doesn't reach.

define amdgpu_kernel void @saxpy(i32 %a, ptr addrspace(1) %x, ptr addrspace(1) %y) {
entry:
  %tid = call i32 @llvm.amdgcn.workitem.id.x()
  %xi  = getelementptr i32, ptr addrspace(1) %x, i32 %tid
  %yi  = getelementptr i32, ptr addrspace(1) %y, i32 %tid
  %xv  = load i32, ptr addrspace(1) %xi, align 4
  %yv  = load i32, ptr addrspace(1) %yi, align 4
  %mul = mul i32 %a, %xv
  %sum = add i32 %mul, %yv
  store i32 %sum, ptr addrspace(1) %yi, align 4
  ret void
}

declare i32 @llvm.amdgcn.workitem.id.x()
