// Two modules defining the same type name must be a compile error
// (fsc keys record/union layouts by bare type name across all files).
module A =
    type Cfg = { X: int; Y: int }
    let sumA (c: Cfg) = c.X + c.Y
module B =
    type Cfg = { Name: string; Z: int }
    let sumB (c: Cfg) = c.Z
A.sumA { X = 1; Y = 2 } + B.sumB { Name = "b"; Z = 3 }
