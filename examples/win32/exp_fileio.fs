/// Experiment 10 — headless binary and Windows profile API round trips.
/// W = wrote, R<n> = bytes read, M/X = bytes match/mismatch,
/// I/x = INI value matched/did not match. Expected: W R16 M I.
[<AutoOpen>]
module ExpFileIO

open System.IO
open System.Runtime.InteropServices

let run () =
    let directory = Directory.CreateTempSubdirectory "fsc-fileio-"
    try
        let dataPath = Path.Combine(directory.FullName, "fsctest.dat")
        let expected = Array.init 16 (fun i -> byte (int 'A' + i))
        File.WriteAllBytes(dataPath, expected)
        let actual = File.ReadAllBytes dataPath
        let bytesMatch = actual = expected

        // An absolute path makes the profile APIs use this file, not the Windows directory.
        let iniPath = Path.Combine(directory.FullName, "fsctest.ini")
        let iniMatches =
            if W32_WritePrivateProfileStringA "sec" "key" "hello" iniPath = 0 then false
            else
                let capacity = 64
                let buffer = Marshal.AllocHGlobal capacity
                try
                    let count = int (W32_GetPrivateProfileStringA "sec" "key" "" buffer (uint32 capacity) iniPath)
                    count = 5 && Marshal.PtrToStringAnsi(buffer, count) = "hello"
                finally
                    Marshal.FreeHGlobal buffer

        printfn "W R%d %c %c" actual.Length (if bytesMatch then 'M' else 'X') (if iniMatches then 'I' else 'x')
        if not (bytesMatch && iniMatches) then
            invalidOp "The file or INI round trip did not reproduce the original value."
    finally
        directory.Delete true
