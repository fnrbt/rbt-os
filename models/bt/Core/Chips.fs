/// Controller identities (version, features, buffers) of the emulated chips.
namespace FakeBt

module Chips =
    /// Intel AX211 Bluetooth (CNVi, firmware ibt-0040-0041): BT 5.3, Intel (2).
    let ax211Ident : Identity =
        { HciVer = 0x0C; HciRev = 0x0000; LmpVer = 0x0C; Manufacturer = 2; LmpSubver = 0x0000
          Features = [| 0xBFuy; 0xFEuy; 0x0Fuy; 0xFEuy; 0xDBuy; 0xFFuy; 0x7Buy; 0x87uy |]
          Features2 = [| 0x00uy; 0x03uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
          LeFeatures = [| 0x7Fuy; 0x59uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
          LeStates = [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0x03uy; 0uy; 0uy |]
          Commands = Identity.implemented
          AclMtu = 1021; AclPkts = 4; ScoMtu = 96; ScoPkts = 6; LeAclMtu = 251; LeAclPkts = 12
          AcceptListSize = 25; ResolvListSize = 25; NumAdvSets = 12; MaxAdvDataLen = 1650
          MaxTxOctets = 251; MaxTxTime = 17040; MaxRxOctets = 251; MaxRxTime = 17040
          InqRspTxPower = 0; AdvTxPower = 0; MinTxPower = -60; MaxTxPower = 12
          NumSupportedIac = 2; Codecs = [ 0x02; 0x03; 0x05 ]; MaxEncKeySize = 16 }
    /// MediaTek MT7922: BT 5.3, MediaTek (70).
    let mt7922Ident : Identity =
        { ax211Ident with Manufacturer = 70; AclMtu = 1021; AclPkts = 6; ScoMtu = 240; ScoPkts = 8
                          LeAclPkts = 0; NumAdvSets = 16 }

