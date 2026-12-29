const std = @import("std");

// The selector is built with the Microsoft x64 ABI, which is also UEFI's C ABI.
export fn rbt_sha256(data: [*]const u8, len: usize, out: *[32]u8) callconv(.Win64) void {
    std.crypto.hash.sha2.Sha256.hash(data[0..len], out, .{});
}
