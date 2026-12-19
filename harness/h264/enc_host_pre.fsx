// Host-only byte-addressed memory backing for the typed encoder API.
open System
[<Measure>] type bytes
[<Measure>] type kva
type KPtr = int64<kva>
let kptrOf (x:int64) : KPtr = x * 1L<kva>
let mem = Array.zeroCreate<byte> (4*1024*1024)
let ptrRead8 (a:int) = int mem.[a]
let ptrWrite32 (a:int) (v:int) = for i=0 to 3 do mem.[a+i] <- byte (v >>> (8*i))
let kAdd (p:KPtr) (o:int<bytes>) = p + int64 (int o) * 1L<kva>
let kRd8 (p:KPtr) (o:int<bytes>) = int mem.[int p + int o]
let kRd16 (p:KPtr) (o:int<bytes>) = int (BitConverter.ToUInt16(mem,int p + int o))
let kRd32 (p:KPtr) (o:int<bytes>) = BitConverter.ToInt32(mem,int p + int o)
let kRd64 (p:KPtr) (o:int<bytes>) = BitConverter.ToInt64(mem,int p + int o)
let kWr8 (p:KPtr) (o:int<bytes>) (v:int) = mem.[int p + int o] <- byte v
let kWr16 (p:KPtr) (o:int<bytes>) (v:int) = Array.Copy(BitConverter.GetBytes(uint16 v),0,mem,int p + int o,2)
let kWr64 (p:KPtr) (o:int<bytes>) (v:int64) = Array.Copy(BitConverter.GetBytes(v),0,mem,int p + int o,8)
let kRdPtr p o = kptrOf (kRd64 p o)
let kWrPtr p o (v:KPtr) = kWr64 p o (int64 v)


