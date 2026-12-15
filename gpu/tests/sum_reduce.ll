; ModuleID = 'sum_reduce'
target triple = "amdgcn-amd-amdhsa"

; Each lane writes a[tid] to LDS[tid]. After a barrier, lane 0 loops over
; the LDS, sums all 64 elements, and writes the total to c[0]. Other lanes
; are inactive in the sum loop. Exercises LDS round-trip plus a uniform
; loop running on a single lane.

@s = external addrspace(3) global [64 x i32]

define amdgpu_kernel void @sum_reduce(ptr addrspace(1) %a, ptr addrspace(1) %c) {
entry:
  %tid = call i32 @llvm.amdgcn.workitem.id.x()
  %ai  = getelementptr i32, ptr addrspace(1) %a, i32 %tid
  %av  = load i32, ptr addrspace(1) %ai, align 4
  %si  = getelementptr [64 x i32], ptr addrspace(3) @s, i32 0, i32 %tid
  store i32 %av, ptr addrspace(3) %si, align 4
  call void @llvm.amdgcn.s.barrier()
  %tid0 = icmp eq i32 %tid, 0
  br i1 %tid0, label %loop, label %done

loop:
  %j   = phi i32 [0, %entry], [%jn, %loop]
  %acc = phi i32 [0, %entry], [%nacc, %loop]
  %sp  = getelementptr [64 x i32], ptr addrspace(3) @s, i32 0, i32 %j
  %sv  = load i32, ptr addrspace(3) %sp, align 4
  %nacc = add i32 %acc, %sv
  %jn  = add i32 %j, 1
  %end = icmp eq i32 %jn, 64
  br i1 %end, label %store, label %loop

store:
  store i32 %nacc, ptr addrspace(1) %c, align 4
  br label %done

done:
  ret void
}

declare i32 @llvm.amdgcn.workitem.id.x()
declare void @llvm.amdgcn.s.barrier()
