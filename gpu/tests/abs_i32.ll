; ModuleID = 'abs_i32'
target triple = "amdgcn-amd-amdhsa"

define amdgpu_kernel void @abs_i32(ptr addrspace(1) %a, ptr addrspace(1) %c) {
entry:
  %tid = call i32 @llvm.amdgcn.workitem.id.x()
  %ai  = getelementptr i32, ptr addrspace(1) %a, i32 %tid
  %ci  = getelementptr i32, ptr addrspace(1) %c, i32 %tid
  %x   = load i32, ptr addrspace(1) %ai, align 4
  %neg = icmp slt i32 %x, 0
  %nx  = sub i32 0, %x
  %r   = select i1 %neg, i32 %nx, i32 %x
  store i32 %r, ptr addrspace(1) %ci, align 4
  ret void
}

declare i32 @llvm.amdgcn.workitem.id.x()
