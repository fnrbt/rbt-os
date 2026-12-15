; ModuleID = 'vadd'
target triple = "amdgcn-amd-amdhsa"

define amdgpu_kernel void @vadd(ptr addrspace(1) %a, ptr addrspace(1) %b, ptr addrspace(1) %c) {
entry:
  %tid = call i32 @llvm.amdgcn.workitem.id.x()
  %ai  = getelementptr i32, ptr addrspace(1) %a, i32 %tid
  %bi  = getelementptr i32, ptr addrspace(1) %b, i32 %tid
  %ci  = getelementptr i32, ptr addrspace(1) %c, i32 %tid
  %x   = load i32, ptr addrspace(1) %ai, align 4
  %y   = load i32, ptr addrspace(1) %bi, align 4
  %s   = add i32 %x, %y
  store i32 %s, ptr addrspace(1) %ci, align 4
  ret void
}

declare i32 @llvm.amdgcn.workitem.id.x()
