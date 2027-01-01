/// Deduplicated Win64 PE-boundary ABI exports for Win10Adv (`NtProcPipeJob`,
/// `Win10NetCrypto`, `Win10ThreadPool`) inside unified `rbt_nt_edge.dll`.
/// Excludes the 28 core exports already defined by `NtExports.fs`, `NtKernelFill.fs`,
/// and `Win10CoreUnified.fs` so there are ZERO duplicate symbols.
/// 100% pure F# (ZERO C production code).
module Win10AdvEdgeExports

open System.Runtime.InteropServices
open EnvironmentBuffers
open NtPal
open NtHandleTable
open NtSync
open NtFileDirect
open NtProcPipeJob
open Win10NetCrypto
open Win10ThreadPool

// Private runtime / capability / diagnostic hooks
[<UnmanagedCallersOnly(EntryPoint = "rbt_win10adv_grant_pipe_scope")>]
let expGrantPipeScope (prefixUtf16: int64) : int64 =
    if grantPipeNamespaceScopeCodes (readUtf16Codes prefixUtf16 256) then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_win10adv_clear_pipe_scopes")>]
let expClearPipeScopes () : unit = clearPipeNamespaceScopes ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_win10adv_grant_launch_scope")>]
let expGrantLaunchScope (prefixUtf16: int64) : int64 =
    if grantLaunchScopeCodes (readUtf16Codes prefixUtf16 512) then 1L else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_win10adv_clear_launch_scopes")>]
let expClearLaunchScopes () : unit = clearLaunchScopes ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_win10adv_set_net_cap")>]
let expSetNetCap (mask: int64) : unit = setNetCapability mask

[<UnmanagedCallersOnly(EntryPoint = "rbt_win10adv_set_dpapi_domain")>]
let expSetDpapiDomain (domId: int64) : unit = setDpapiCapabilityDomain domId

[<UnmanagedCallersOnly(EntryPoint = "rbt_win10adv_clear_trust_roots")>]
let expClearTrustRoots () : unit = clearTrustRoots ()

// MODULE 1 Exports: Named Pipes, JobObject, Multi-Process (NtProcPipeJob)
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateNamedPipeW")>]
let expCreateNamedPipeW (n: int64) (om: int64) (pm: int64) (mi: int64) (os: int64) (is_: int64) (dt: int64) (sa: int64) : int64 =
    createNamedPipeW n om pm mi os is_ dt sa

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ConnectNamedPipe")>]
let expConnectNamedPipe (h: int64) (ov: int64) : int64 = connectNamedPipe h ov

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DisconnectNamedPipe")>]
let expDisconnectNamedPipe (h: int64) : int64 = disconnectNamedPipe h

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitNamedPipeW")>]
let expWaitNamedPipeW (n: int64) (t: int64) : int64 = waitNamedPipeW n t

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CallNamedPipeW")>]
let expCallNamedPipeW (n: int64) (ib: int64) (is_: int64) (ob: int64) (os: int64) (br: int64) (t: int64) : int64 =
    callNamedPipeW n ib is_ ob os br t

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_PeekNamedPipe")>]
let expPeekNamedPipe (h: int64) (buf: int64) (sz: int64) (br: int64) (avail: int64) (left: int64) : int64 =
    peekNamedPipe h buf sz br avail left

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetNamedPipeHandleState")>]
let expSetNamedPipeHandleState (h: int64) (m: int64) (mc: int64) (ct: int64) : int64 =
    setNamedPipeHandleState h m mc ct

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNamedPipeInfo")>]
let expGetNamedPipeInfo (h: int64) (fl: int64) (os: int64) (is_: int64) (mi: int64) : int64 =
    getNamedPipeInfo h fl os is_ mi

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNamedPipeHandleStateW")>]
let expGetNamedPipeHandleStateW (h: int64) (st: int64) (ci: int64) (mc: int64) (ct: int64) (un: int64) (nu: int64) : int64 =
    getNamedPipeHandleStateW h st ci mc ct un nu

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TransactNamedPipe")>]
let expTransactNamedPipe (h: int64) (ib: int64) (is_: int64) (ob: int64) (os: int64) (br: int64) (ov: int64) : int64 =
    transactNamedPipe h ib is_ ob os br ov

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreatePipe")>]
let expCreatePipe (hr: int64) (hw: int64) (sa: int64) (sz: int64) : int64 =
    createPipe hr hw sa sz

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateJobObjectW")>]
let expCreateJobObjectW (sa: int64) (n: int64) : int64 = createJobObjectW sa n

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenJobObjectW")>]
let expOpenJobObjectW (acc: int64) (inh: int64) (n: int64) : int64 = openJobObjectW acc inh n

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AssignProcessToJobObject")>]
let expAssignProcessToJobObject (hj: int64) (hp: int64) : int64 = assignProcessToJobObject hj hp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetInformationJobObject")>]
let expSetInformationJobObject (hj: int64) (cls: int64) (info: int64) (len: int64) : int64 =
    setInformationJobObject hj cls info len

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryInformationJobObject")>]
let expQueryInformationJobObject (hj: int64) (cls: int64) (info: int64) (len: int64) (ret: int64) : int64 =
    queryInformationJobObject hj cls info len ret

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TerminateJobObject")>]
let expTerminateJobObject (hj: int64) (code: int64) : int64 = terminateJobObject hj code

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsProcessInJob")>]
let expIsProcessInJob (hp: int64) (hj: int64) (res: int64) : int64 = isProcessInJob hp hj res

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeProcThreadAttributeList")>]
let expInitProcAttrList (al: int64) (cnt: int64) (fl: int64) (sz: int64) : int64 =
    initializeProcThreadAttributeList al cnt fl sz

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_UpdateProcThreadAttribute")>]
let expUpdateProcAttr (al: int64) (fl: int64) (attr: int64) (v: int64) (sz: int64) (prev: int64) (ret: int64) : int64 =
    updateProcThreadAttribute al fl attr v sz prev ret

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeleteProcThreadAttributeList")>]
let expDeleteProcAttrList (al: int64) : unit = deleteProcThreadAttributeList al

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateProcessW")>]
let expCreateProcessW (app: int64) (cmd: int64) (pa: int64) (ta: int64) (inh: int64) (fl: int64) (env: int64) (cwd: int64) (si: int64) (pi: int64) : int64 =
    createProcessW app cmd pa ta inh fl env cwd si pi

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenProcess")>]
let expOpenProcess (acc: int64) (inh: int64) (pid: int64) : int64 = openProcess acc inh pid

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ProcessIdToSessionId")>]
let expProcessIdToSessionId (pid: int64) (sid: int64) : int64 = processIdToSessionId pid sid

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateRestrictedToken")>]
let expCreateRestrictedToken (ex: int64) (fl: int64) (dsc: int64) (ds: int64) (dpc: int64) (dp: int64) (rsc: int64) (rs: int64) (nt: int64) : int64 =
    createRestrictedToken ex fl dsc ds dpc dp rsc rs nt

// MODULE 2 Exports: crypt32.dll, dnsapi.dll, iphlpapi.dll, winhttp.dll
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertOpenSystemStoreW")>]
let expCertOpenSystemStoreW (p: int64) (s: int64) : int64 = certOpenSystemStoreW p s

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertOpenStore")>]
let expCertOpenStore (prov: int64) (enc: int64) (hc: int64) (fl: int64) (para: int64) : int64 =
    certOpenStore prov enc hc fl para

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertCloseStore")>]
let expCertCloseStore (hs: int64) (fl: int64) : int64 = certCloseStore hs fl

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertEnumCertificatesInStore")>]
let expCertEnumCertificatesInStore (hs: int64) (prev: int64) : int64 =
    certEnumCertificatesInStore hs prev

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertFindCertificateInStore")>]
let expCertFindCertificateInStore (hs: int64) (enc: int64) (ff: int64) (ft: int64) (fp: int64) (prev: int64) : int64 =
    certFindCertificateInStore hs enc ff ft fp prev

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertCreateCertificateContext")>]
let expCertCreateCertificateContext (enc: int64) (pb: int64) (cb: int64) : int64 =
    certCreateCertificateContext enc pb cb

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertDuplicateCertificateContext")>]
let expCertDuplicateCertificateContext (ctx: int64) : int64 =
    certDuplicateCertificateContext ctx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertFreeCertificateContext")>]
let expCertFreeCertificateContext (ctx: int64) : int64 =
    certFreeCertificateContext ctx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertAddCertificateContextToStore")>]
let expCertAddCertificateContextToStore (hs: int64) (ctx: int64) (disp: int64) (outCtx: int64) : int64 =
    certAddCertificateContextToStore hs ctx disp outCtx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertGetNameStringW")>]
let expCertGetNameStringW (ctx: int64) (t: int64) (fl: int64) (tp: int64) (buf: int64) (cch: int64) : int64 =
    certGetNameStringW ctx t fl tp buf cch

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertGetCertificateChain")>]
let expCertGetCertificateChain (eng: int64) (ctx: int64) (tm: int64) (addSt: int64) (para: int64) (fl: int64) (rsv: int64) (outCh: int64) : int64 =
    certGetCertificateChain eng ctx tm addSt para fl rsv outCh

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertVerifyCertificateChainPolicy")>]
let expCertVerifyCertificateChainPolicy (oid: int64) (ch: int64) (para: int64) (st: int64) : int64 =
    certVerifyCertificateChainPolicy oid ch para st

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CertFreeCertificateChain")>]
let expCertFreeCertificateChain (ch: int64) : unit = certFreeCertificateChain ch

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptProtectData")>]
let expCryptProtectData (di: int64) (ds: int64) (ent: int64) (rsv: int64) (pr: int64) (fl: int64) (dout: int64) : int64 =
    cryptProtectData di ds ent rsv pr fl dout

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CryptUnprotectData")>]
let expCryptUnprotectData (di: int64) (pds: int64) (ent: int64) (rsv: int64) (pr: int64) (fl: int64) (dout: int64) : int64 =
    cryptUnprotectData di pds ent rsv pr fl dout

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DnsQuery_W")>]
let expDnsQueryW (n: int64) (t: int64) (opt: int64) (ex: int64) (res: int64) (rsv: int64) : int64 =
    dnsQueryW n t opt ex res rsv

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DnsQuery_UTF8")>]
let expDnsQueryUtf8 (n: int64) (t: int64) (opt: int64) (ex: int64) (res: int64) (rsv: int64) : int64 =
    dnsQueryUtf8 n t opt ex res rsv

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DnsRecordListFree")>]
let expDnsRecordListFree (rl: int64) (ft: int64) : unit = dnsRecordListFree rl ft

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetAdaptersAddresses")>]
let expGetAdaptersAddresses (fam: int64) (fl: int64) (rsv: int64) (aa: int64) (sz: int64) : int64 =
    getAdaptersAddresses fam fl rsv aa sz

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetAdaptersInfo")>]
let expGetAdaptersInfo (ai: int64) (sz: int64) : int64 = getAdaptersInfo ai sz

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetBestInterfaceEx")>]
let expGetBestInterfaceEx (dst: int64) (idx: int64) : int64 = getBestInterfaceEx dst idx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNetworkParams")>]
let expGetNetworkParams (fi: int64) (sz: int64) : int64 = getNetworkParams fi sz

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_NotifyAddrChange")>]
let expNotifyAddrChange (h: int64) (ov: int64) : int64 = notifyAddrChange h ov

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpOpen")>]
let expWinHttpOpen (ag: int64) (at: int64) (px: int64) (pb: int64) (fl: int64) : int64 =
    winHttpOpen ag at px pb fl

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpConnect")>]
let expWinHttpConnect (hs: int64) (sn: int64) (pt: int64) (rsv: int64) : int64 =
    winHttpConnect hs sn pt rsv

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpOpenRequest")>]
let expWinHttpOpenRequest (hc: int64) (vb: int64) (obj: int64) (ver: int64) (rf: int64) (acc: int64) (fl: int64) : int64 =
    winHttpOpenRequest hc vb obj ver rf acc fl

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpAddRequestHeaders")>]
let expWinHttpAddRequestHeaders (hr: int64) (hdr: int64) (len: int64) (m: int64) : int64 =
    winHttpAddRequestHeaders hr hdr len m

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpSendRequest")>]
let expWinHttpSendRequest (hr: int64) (hdr: int64) (hl: int64) (opt: int64) (ol: int64) (tl: int64) (ctx: int64) : int64 =
    winHttpSendRequest hr hdr hl opt ol tl ctx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpReceiveResponse")>]
let expWinHttpReceiveResponse (hr: int64) (rsv: int64) : int64 = winHttpReceiveResponse hr rsv

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpQueryHeaders")>]
let expWinHttpQueryHeaders (hr: int64) (il: int64) (nm: int64) (buf: int64) (len: int64) (idx: int64) : int64 =
    winHttpQueryHeaders hr il nm buf len idx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpQueryDataAvailable")>]
let expWinHttpQueryDataAvailable (hr: int64) (av: int64) : int64 = winHttpQueryDataAvailable hr av

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpReadData")>]
let expWinHttpReadData (hr: int64) (buf: int64) (nr: int64) (rd: int64) : int64 =
    winHttpReadData hr buf nr rd

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpCloseHandle")>]
let expWinHttpCloseHandle (hi: int64) : int64 = winHttpCloseHandle hi

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpSetOption")>]
let expWinHttpSetOption (hi: int64) (opt: int64) (buf: int64) (len: int64) : int64 =
    winHttpSetOption hi opt buf len

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpGetIEProxyConfigForCurrentUser")>]
let expWinHttpGetIEProxyConfig (cfg: int64) : int64 = winHttpGetIEProxyConfigForCurrentUser cfg

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WinHttpGetProxyForUrl")>]
let expWinHttpGetProxyForUrl (hs: int64) (url: int64) (ao: int64) (pi: int64) : int64 =
    winHttpGetProxyForUrl hs url ao pi

// MODULE 3 Exports: Thread Pool & Modern Win10/11 Core APIs
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateThreadpool")>]
let expCreateThreadpool (r: int64) : int64 = createThreadpool r

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseThreadpool")>]
let expCloseThreadpool (p: int64) : unit = closeThreadpool p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetThreadpoolThreadMaximum")>]
let expSetTpMax (p: int64) (m: int64) : unit = setThreadpoolThreadMaximum p m

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetThreadpoolThreadMinimum")>]
let expSetTpMin (p: int64) (m: int64) : int64 = setThreadpoolThreadMinimum p m

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateThreadpoolCleanupGroup")>]
let expCreateTpCg () : int64 = createThreadpoolCleanupGroup ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseThreadpoolCleanupGroupMembers")>]
let expCloseTpCgMembers (cg: int64) (cancel: int64) (ctx: int64) : unit =
    closeThreadpoolCleanupGroupMembers cg cancel ctx

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseThreadpoolCleanupGroup")>]
let expCloseTpCg (cg: int64) : unit = closeThreadpoolCleanupGroup cg

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateThreadpoolWork")>]
let expCreateTpWork (cb: int64) (pv: int64) (env: int64) : int64 = createThreadpoolWork cb pv env

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SubmitThreadpoolWork")>]
let expSubmitTpWork (w: int64) : unit = submitThreadpoolWork w

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitForThreadpoolWorkCallbacks")>]
let expWaitTpWork (w: int64) (c: int64) : unit = waitForThreadpoolWorkCallbacks w c

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseThreadpoolWork")>]
let expCloseTpWork (w: int64) : unit = closeThreadpoolWork w

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_TrySubmitThreadpoolCallback")>]
let expTrySubmitTpCb (cb: int64) (pv: int64) (env: int64) : int64 = trySubmitThreadpoolCallback cb pv env

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateThreadpoolTimer")>]
let expCreateTpTimer (cb: int64) (pv: int64) (env: int64) : int64 = createThreadpoolTimer cb pv env

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetThreadpoolTimer")>]
let expSetTpTimer (t: int64) (due: int64) (per: int64) (win: int64) : unit = setThreadpoolTimer t due per win

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsThreadpoolTimerSet")>]
let expIsTpTimerSet (t: int64) : int64 = isThreadpoolTimerSet t

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitForThreadpoolTimerCallbacks")>]
let expWaitTpTimer (t: int64) (c: int64) : unit = waitForThreadpoolTimerCallbacks t c

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseThreadpoolTimer")>]
let expCloseTpTimer (t: int64) : unit = closeThreadpoolTimer t

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateThreadpoolWait")>]
let expCreateTpWait (cb: int64) (pv: int64) (env: int64) : int64 = createThreadpoolWait cb pv env

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetThreadpoolWait")>]
let expSetTpWait (w: int64) (h: int64) (to_: int64) : unit = setThreadpoolWait w h to_

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WaitForThreadpoolWaitCallbacks")>]
let expWaitTpWait (w: int64) (c: int64) : unit = waitForThreadpoolWaitCallbacks w c

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseThreadpoolWait")>]
let expCloseTpWait (w: int64) : unit = closeThreadpoolWait w

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetLogicalProcessorInformationEx")>]
let expGetLogicalProcInfoEx (rel: int64) (buf: int64) (len: int64) : int64 =
    getLogicalProcessorInformationEx rel buf len

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFileInformationByHandleEx")>]
let expGetFileInfoByHandleEx (hf: int64) (cls: int64) (buf: int64) (sz: int64) : int64 =
    getFileInformationByHandleEx hf cls buf sz

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetFileInformationByHandle")>]
let expSetFileInfoByHandle (hf: int64) (cls: int64) (buf: int64) (sz: int64) : int64 =
    setFileInformationByHandle hf cls buf sz

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CopyFile2")>]
let expCopyFile2 (src: int64) (dst: int64) (ext: int64) : int64 = copyFile2 src dst ext
