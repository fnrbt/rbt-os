/// LMAC state the WM firmware programs from DEV_INFO / BSS_INFO / STA_REC:
/// own MACs, BSS entries and WTBL (per-peer) entries.
namespace FakeWifi.Mt7922

open System
open System.Collections.Generic

type OwnMac =
    { OmacIdx: int
      BandIdx: int
      mutable Active: bool
      mutable Addr: byte[] }

type BssInfo =
    { BssIdx: int
      mutable Active: bool
      mutable OmacIdx: int
      mutable ConnType: uint32
      mutable ConnState: int
      mutable Bssid: byte[]
      mutable BmcWlanIdx: int
      mutable StaIdx: int
      mutable BcnInterval: int
      mutable Dtim: int
      mutable PhyMode: int
      mutable PhyModeExt: int
      mutable Band: int
      mutable Channel: int
      mutable CenterCh: int
      mutable Bw: int
      mutable Ps: bool
      mutable BcnFilter: bool }

type Wtbl =
    { WlanIdx: int
      mutable Valid: bool
      mutable BssIdx: int
      mutable Peer: byte[]
      mutable ConnState: int
      mutable Aid: int
      mutable QoS: bool
      mutable Ht: bool
      mutable Vht: bool
      mutable He: bool
      mutable HdrTrans: bool
      mutable HdrTransToDs: bool
      mutable HdrTransFromDs: bool
      mutable Authorized: bool }

module Lmac =
    let newBss idx =
        { BssIdx = idx; Active = false; OmacIdx = 0; ConnType = 0u; ConnState = 0; Bssid = Array.zeroCreate 6
          BmcWlanIdx = 0; StaIdx = 0; BcnInterval = 100; Dtim = 1; PhyMode = 0; PhyModeExt = 0
          Band = 0; Channel = 0; CenterCh = 0; Bw = 0; Ps = false; BcnFilter = false }
    let newWtbl idx =
        { WlanIdx = idx; Valid = false; BssIdx = 0; Peer = Array.zeroCreate 6; ConnState = 0; Aid = 0
          QoS = false; Ht = false; Vht = false; He = false; HdrTrans = false; HdrTransToDs = false
          HdrTransFromDs = false; Authorized = false }
