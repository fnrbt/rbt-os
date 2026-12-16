/// Shared context handed to every IP block: registers, chip table, host
/// (DMA/IRQ/log), clock, and the carve-out geometry.
namespace FakeAmd

type Ctx =
    { Chip: ChipDesc
      Opts: AmdOptions
      Regs: RegFile
      Host: IAmdHost
      Clock: IDeviceClock
      Linter: Lint
      /// Guest-physical base and size of the UMA carve-out (VRAM).
      VramBase: uint64
      VramSize: uint64 }
    member c.Log(msg: string) = c.Host.Log(0, msg)
    member c.Warn(msg: string) = c.Host.Log(1, msg)
    /// Programming real hardware rejects, or that the model does not understand.
    member c.Lint(rule: string, key: string, detail: string) = c.Linter.Report(rule, key, detail)
    /// Absolute dword address of a register: segment base[idx] + offset.
    member c.Reg(ip: HwIp, idx: int, off: int) = c.Chip.Bases.[ip].[idx] + off

/// An IP block instance (one per HwIp the chip has), versioned like amdgpu's.
[<AbstractClass>]
type IpBlock(ctx: Ctx, ip: HwIp) =
    member _.Ctx = ctx
    member _.Ip = ip
    member _.Version = Chips.ipVersion ctx.Chip ip
    member this.Name = ip.ToString() + " " + (match this.Version with Some v -> v.ToString() | None -> "-")
    /// Claim registers and set power-on values.  Called at create and on
    /// every device reset (after the register file is cleared).
    abstract Reset : unit -> unit
