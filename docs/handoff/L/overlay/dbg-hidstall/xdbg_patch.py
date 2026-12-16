import sys,re
p=sys.argv[1]; depth=sys.argv[2]
s=open(p).read()
def rep(a,b,cnt=1):
    global s
    assert s.count(a)==cnt, (a, s.count(a))
    s=s.replace(a,b)
rep("let usbHidDepth = 4\n", "let usbHidDepth = %s\n" % depth)
# per-completion trace at the top of xhciHidDone
rep("let xhciHidDone (slot: int) (cc: int) =\n",
"""let xdbgHid (slot: int) (cc: int) =
    putS "[XDBG] hid slot="
    putd slot
    putS " cc="
    putd cc
    putS " i="
    putd usbHidNext.[slot]
    putS " trb="
    putx32 xEvtParamLo
    putS " rep="
    putx (ptrRead64 (usbHidBuf.[slot] + usbHidNext.[slot] * 8))
    putS " ev="
    putd xhciEvtIdx
    nl ()

let xhciHidDone (slot: int) (cc: int) =
    xdbgHid slot cc
""")
rep("""        if slot < 128 && usbIntDci.[slot] = ep && ep <> 0 && usbHidArmed.[slot] > 0 then
            xhciHidDone slot (trbCompCode xEvtStatus)
""","""        xhciXferAsync slot ep
""")
rep("let xhciDispatchAsync () =\n", """let xdbgUnmatched (slot: int) (ep: int) =
    putS "[XDBG] unmatched xfer slot="
    putd slot
    putS " ep="
    putd ep
    putS " cc="
    putd (trbCompCode xEvtStatus)
    putS " armed="
    putd usbHidArmed.[slot &&& 127]
    putS " trb="
    putx32 xEvtParamLo
    nl ()

let xhciXferAsync (slot: int) (ep: int) =
    if slot < 128 && usbIntDci.[slot] = ep && ep <> 0 && usbHidArmed.[slot] > 0 then
        xhciHidDone slot (trbCompCode xEvtStatus)
    else xdbgUnmatched slot ep

let xhciDispatchAsync () =
""")
rep("    xWaitSlot <- 0\n", """    xdbgFound found
    xWaitSlot <- 0
""")
rep("let xhciWaitEvent (evtType: int) =\n", """let xdbgFoundXfer () =
    let slot = trbSlotId xEvtControl
    let ep = (xEvtControl >>> 16) &&& 0x1F
    if xWaitSlot = 0 || slot <> xWaitSlot || ep <> xWaitEp then
        putS "[XDBG] sync wait took xfer slot="
        putd slot
        putS " ep="
        putd ep
        putS " want="
        putd xWaitSlot
        putS "/"
        putd xWaitEp
        nl ()

let xdbgFound (found: int) =
    if found = 1 && trbType xEvtControl = TRB_TRANSFER_EVENT then xdbgFoundXfer ()

let xhciWaitEvent (evtType: int) =
""")
rep("let rec usbDrvLoop () =\n", """let mutable xdbgNext = 0
let xdbgSlot (slot: int) =
    let dci = usbIntDci.[slot]
    let oc = xhciOutCtx.[slot]
    let idx = slot * 32 + dci
    putS "[XDBG] watch slot="
    putd slot
    putS " kind="
    putd usbKind.[slot]
    putS " armed="
    putd usbHidArmed.[slot]
    putS " next="
    putd usbHidNext.[slot]
    putS " trIdx="
    putd xhciTrIdx.[idx]
    putS " trCyc="
    putd xhciTrCycle.[idx]
    putS " epState="
    putd (ptrRead32 (oc + dci * xhciCtxSize) &&& 7)
    putS " epDeq="
    putx32 (ptrRead32 (oc + dci * xhciCtxSize + 8))
    putS " lost="
    putd usbHidLost
    nl ()
let rec xdbgSlots (slot: int) =
    if slot < 16 then
        if usbIntDci.[slot] <> 0 then xdbgSlot slot
        xdbgSlots (slot + 1)
let xdbgWatch () =
    let now = cpuRdtsc ()
    if tscPerUs > 0 && now > xdbgNext then
        xdbgNext <- now + tscPerUs * 3000000
        putS "[XDBG] evt idx="
        putd xhciEvtIdx
        putS " cyc="
        putd xhciEvtCycle
        putS " nextCtrl="
        putx32 (ptrRead32 (xhciEvtRing + xhciEvtIdx * 16 + 12))
        putS " iman="
        putx32 (ptrRead32 (xhciRtBase + 0x20))
        putS " erdp="
        putx32 (ptrRead32 (xhciRtBase + 0x38))
        nl ()
        xdbgSlots 1

let rec usbDrvLoop () =
    xdbgWatch ()
""")
rep("let mutable usbHidTrace = 0\n", "let mutable usbHidTrace = 1\n")
open(p,'w').write(s)
