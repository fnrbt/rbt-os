/// Channel profiles the firmware reports: the NVM default (NVM_GET_INFO v4)
/// and per-MCC (LAR) profiles (MCC_UPDATE_CMD).  Index order is iwlwifi's
/// iwl_uhb_nvm_channels (14 + 37 + 59 = 110 entries) used for AX210-family
/// devices.  Flags: enum iwl_nvm_channel_flags.
namespace FakeWifi

module Regd =
    let VALID = 1u
    let IBSS = 2u
    let ACTIVE = 8u
    let RADAR = 0x10u
    let INDOOR = 0x20u
    let GO_CONC = 0x40u
    let W20 = 0x100u
    let W40 = 0x200u
    let W80 = 0x400u
    let W160 = 0x800u
    let VLP = 0x2000u

    let ch2g = [| 1 .. 14 |]
    let ch5g = [| 36; 40; 44; 48; 52; 56; 60; 64; 68; 72; 76; 80; 84; 88; 92; 96; 100; 104; 108; 112
                  116; 120; 124; 128; 132; 136; 140; 144; 149; 153; 157; 161; 165; 169; 173; 177; 181 |]
    let ch6g = [| 1 .. 4 .. 233 |]
    let channels = Array.concat [ ch2g |> Array.map (fun c -> 0, c); ch5g |> Array.map (fun c -> 1, c); ch6g |> Array.map (fun c -> 2, c) ]
    let count = channels.Length   // 110

    let private wide5 = W20 ||| W40 ||| W80 ||| W160
    /// World / NVM default ("00"): 2.4 GHz 1-11 active, 12-13 passive; 5 GHz
    /// UNII-1..3 valid but passive (no-IR), DFS radar; 6 GHz passive.
    let private profileFor (mcc: string) =
        let lax = mcc <> "00"       // a real country: the usual FCC/ETSI style rules
        channels |> Array.map (fun (band, c) ->
            match band with
            | 0 ->
                if c <= 11 then VALID ||| IBSS ||| ACTIVE ||| W20 ||| W40
                elif c <= 13 then (if lax && mcc <> "US" && mcc <> "CA" then VALID ||| IBSS ||| ACTIVE ||| W20 ||| W40 else VALID ||| W20 ||| W40)
                else 0u
            | 1 ->
                if c <= 48 then (if lax then VALID ||| IBSS ||| ACTIVE ||| wide5 else VALID ||| wide5)
                elif c <= 64 then VALID ||| RADAR ||| wide5
                elif c < 100 then 0u
                elif c <= 144 then VALID ||| RADAR ||| wide5
                elif c <= 165 then (if lax then VALID ||| IBSS ||| ACTIVE ||| W20 ||| W40 ||| W80 else VALID ||| W20 ||| W40 ||| W80)
                elif c <= 177 && lax && mcc = "US" then VALID ||| ACTIVE ||| W20 ||| W40 ||| W80 ||| W160
                else 0u
            | _ ->
                if lax && (mcc = "US" || mcc = "CA" || mcc = "DE" || mcc = "GB" || mcc = "FR") then
                    VALID ||| ACTIVE ||| INDOOR ||| wide5
                elif c <= 93 then VALID ||| wide5
                else 0u)

    let nvmDefault () = profileFor "00"
    let forMcc (mcc: string) = profileFor mcc
