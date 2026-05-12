; ModuleID = 'branchy'
target triple = "amdgcn-amd-amdhsa"

; if a[i] > 0 then cyes[i] = a[i]*2 else cno[i] = -a[i].
; Two separate output buffers prevent LLVM from collapsing into a select.

define amdgpu_kernel void @branchy(ptr addrspace(1) %a, ptr addrspace(1) %cyes, ptr addrspace(1) %cno) {
entry:
  %tid = call i32 @llvm.amdgcn.workitem.id.x()
  %ai  = getelementptr i32, ptr addrspace(1) %a, i32 %tid
  %x   = load i32, ptr addrspace(1) %ai, align 4
  %pos = icmp sgt i32 %x, 0
  br i1 %pos, label %yes, label %no

yes:
  %y    = mul i32 %x, 2
  %yi   = getelementptr i32, ptr addrspace(1) %cyes, i32 %tid
  store i32 %y, ptr addrspace(1) %yi, align 4
  br label %end

no:
  %n    = sub i32 0, %x
  %ni   = getelementptr i32, ptr addrspace(1) %cno, i32 %tid
  store i32 %n, ptr addrspace(1) %ni, align 4
  br label %end

end:
  ret void
}

declare i32 @llvm.amdgcn.workitem.id.x()
