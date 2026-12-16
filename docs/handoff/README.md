# Handoff and continuation index (wind-down 2026-12-16)

Master is the last landed wave (1216-103245) plus tools commits and this directory. Nothing below is applied to the
live tree: unlanded work lives here. The previous index (wind-down 2026-12-15) is in git history.

Fresh clone on a new host: start with [docs/BOOTSTRAP.md](../BOOTSTRAP.md) (layout, what is gitignored and why, rebuild steps, external inputs).
The rbt port (the OS moving from fsc to ../rbt-compiler) is led by RC: [RC.md](RC.md) is the design doc, [RC/HANDOFF.md](RC/HANDOFF.md) the
handoff, `RC/layer/v1/*.fsi` the hardware/runtime layer every driver ports onto. User priority: rbt work (RC, RB*, K*) first.

## Layout

- `<TRACK>.md`: the track's handoff (ownership, landed sets, open bugs, next steps, external inputs).
- `<TRACK>/overlay/`: unsubmitted work at repo-relative paths, with `NOTES.txt` (state, baseline).
- `<TRACK>/sets/<set-id>/`: an unlanded wave set exactly as queued: `files/` (the set's version of each changed file),
  `changes.diff` (against its base baseline), `SET.md` (status PENDING or NOT QUEUED with the last wave result, merge-queue hold, description, `--after` chain, claims,
  the selftest PASS record of this exact set, the track's latest selftest).
  Resubmit with `tools/wave/w submit <TRACK> <dir>/files --desc ... --test ...` (or `w rebase` first), keeping the `--after` chain.
- `main/`: the coordinator's notes, the common brief, the wave protocol and the agent memory.
- `../BOOTSTRAP.md`: fresh-clone/rebuild guide (Z).
- `../../tools/wave/state/`: wave registries (known failures/owners, permanent claims, history).

## Per track

| Track | Handoff | Sets in the export (pending first; `--after`) | Unsubmitted overlay | Next step |
|---|---|---|---|---|
| A | handoff written | `1215-032733-2163513` after Q3 | yes | Fix the audio hook socket path: `${DEV_SOCK_DIR:-$DEV_DIR}` once R5 lands, or A-sockfix now. Resubmit A `--replace --after Q3` (fresh selftest; R prun... |
| A2 | see A.md | `1216-034446-3938575` after A,Q4,J2d | - | see A.md |
| A3 | see A.md | `1216-055006-2354807` after A2,M3,L | - | see A.md |
| A4 | see A.md | `1216-042206-238262` after W | - | see A.md |
| A5 | see A.md | `1216-054039-1845292` after A3,RC | - | see A.md |
| A6 | see A.md | `1216-055947-2813371` after A5,A2,RC.2 | - | see A.md |
| A7 | see A.md | `1216-065529-556442` after A6,RC.5 | - | see A.md |
| AG | no .md | `1216-090550-61040` after G4b | - | - |
| AP | handoff written | `1216-025725-3398332` | yes | Wait for Q5 and then AP2/AP2.2 to land. If either goes red in a gate, read its log first. |
| AP2 | see AP.md | `1216-045935-874299` after Q5 | - | see AP.md |
| AP2.2 | see AP.md | `1216-051520-1002602` after AP2 | - | see AP.md |
| AV | handoff written | `1216-043818-585248` | yes | Land AV, then submit AV.2 (above). |
| B | handoff written | - | yes | Selftest and submit B7.4 (see `overlay/NOTES.txt`). |
| B4 | see B.md | `1216-084811-3764776` | - | see B.md |
| B4.2 | see B.md | `1216-052525-1195524` after B4 | - | see B.md |
| B5 | see B.md | `1216-042802-364727` after B4,G6 | - | see B.md |
| B6 | see B.md | `1216-043248-439879` after B5,G6 | - | see B.md |
| B7 | see B.md | `1216-043253-442328` after B6 | - | see B.md |
| B7.2 | see B.md | `1216-052847-1366765` after B7 | - | see B.md |
| B7.3 | see B.md | `1216-080605-2727673` after B7.2 | - | see B.md |
| BT | handoff written | `1216-051043-961158` | yes | Rebuild nothing in the model unless needed; run `run_bt.sh` for both profiles with the overlay harness: |
| BT.2 | see BT.md | `1216-080959-2794799` after BT | - | see BT.md |
| C | handoff written | `1216-041002-124065` | yes | Selftest the replacement C.3 (handoff/C/overlay) on the current chain; submit --replace --after |
| C.2 | see C.md | `1216-051039-960613` after C | - | see C.md |
| C.3 | see C.md | `1216-062710-3822037` after RC.2,WFk,C | - | see C.md |
| C.4 | see C.md | `1216-070842-1300877` after C.3,RC.4 | - | see C.md |
| E | handoff written | `1216-041119-144557` after J,V5,U4 | yes | E2: run the selftest from overlay/NOTES.txt (with the --patch). On PASS, run `w submit E ... --next`. |
| G1 | handoff written | `1216-101632-1488284` | yes | Watch G1 and G1.2 land (R batches). If a gate fails, fix; keep G1.2 composing behind G1. |
| G1.2 | see G1.md | `1216-053051-1571404` after G1 | - | see G1.md |
| G2 | handoff written | `1215-212636-2718308` | yes | Watch G2, G2.2, G2.3 land (inbox .cache/wave/inbox/G2*.log). On a rejection: read the |
| G2.2 | see G2.md | `1216-042508-301202` after G2 | - | see G2.md |
| G2.3 | see G2.md | `1216-043321-459722` after B7,G2.2 | - | see G2.md |
| G3 | handoff written | - | yes | Watch G3d, G3e, G3g and G3h land. If one is rejected, read `.cache/wave/inbox/G3*.log` and the wave report, fix it and resubmit (selftest first; it is... |
| G3d | see G3.md | `1216-052613-1215223` | - | see G3.md |
| G3e | see G3.md | `1216-051835-1072451` | - | see G3.md |
| G3g | see G3.md | `1216-053018-1534727` | - | see G3.md |
| G3h | see G3.md | `1216-070457-1152643` | - | see G3.md |
| G4 | handoff written | `1215-033110-2223184` after J3c | yes | Get G4 resubmitted with a fresh selftest. No outer `timeout`; VM queue time can take hours. |
| G4b | see G4.md | `1216-084602-3710738` after G4 | - | see G4.md |
| G4h | see G4.md | `1216-094411-550516` after G4b | - | see G4.md |
| G5 | handoff written | `1216-062029-3423367` after G5h | yes | Fix any red pending set (G5h, G5, G5.2). |
| G5.2 | see G5.md | `1216-102257-1707103` after G5 | - | see G5.md |
| G5h | see G5.md | `1216-042304-253140` | - | see G5.md |
| G6 | handoff written | `1216-042620-331415` | yes | Apply the overlay onto the new baseline (3-way). Run the core tests (`B_ROOT=<tree> b build coretests`, then `b slot -- dotnet <dll>`). Run the probes... |
| G6b | see G6.md | `1216-042552-314937` after G6 | - | see G6.md |
| G7 | handoff written | `1216-030947-3531371` | yes | Fix any red in G7 / G7.2 when the waves run (this comes before new work). |
| G7.2 | see G7.md | `1216-102918-1921625` after G7 | - | see G7.md |
| H | handoff written | `1216-103345-2081766` after L | yes | Watch H and H.2 land; fix if red (claims run local KVM; nested SVM works on the dev VM). |
| H.2 | see H.md | `1216-094115-508487` after H | - | see H.md |
| I | handoff written | `1216-104639-2544034` after N2 | yes | If any pending set is rejected: rebuild the chain I -> I3 -> I3.2 (overlays trackI/wave4, wave6b, wave10; copies are in R's export). |
| I2 | see I.md | `1215-211311-2577831` | - | see I.md |
| I3 | see I.md | `1216-065801-740171` after I,N2,LS | - | see I.md |
| I3.2 | see I.md | `1216-104748-2594096` after RC.22,I3 | - | see I.md |
| J | handoff written | `1215-212436-2682354` | yes | Rerun the selftest of overlay set 1 (Ji --replace, --after RC.22,JB, claims test_os_desktop + test_compositor). |
| J2 | handoff written | `1216-104657-2559557` | yes | When J's new `Ji` (--replace --after RC.22, Ji.2 folded in) is queued: selftest + submit the folded overlay as J2f.5 --replace |
| J2b | see J.md | `1216-104658-2560669` after J2 | - | see J.md |
| J2c | see J.md | `1216-104700-2561946` after J2b | - | see J.md |
| J2d | see J.md | `1215-210500-2511806` after J2c | - | see J.md |
| J2e | see J.md | `1216-052325-1149782` after JB,V6,G6b | - | see J.md |
| J2f | see J.md | `1216-052425-1175671` after J2e,B5 | - | see J.md |
| J2f.2 | see J.md | `1216-053329-1702845` after RC,J2f | - | see J.md |
| J2f.3 | see J.md | `1216-055448-2487408` after RC,J2f.2 | - | see J.md |
| J2f.4 | see J.md | `1216-060955-3141330` after RC,J2f.3 | - | see J.md |
| J2f.5 | see J.md | `1216-075916-2269975` after RC,J2f.4 | - | see J.md |
| J3 | handoff written | - | yes | Build and test the GuC backend. |
| J3c | see J.md | `1216-101253-1336035` | - | see J.md |
| J3e | see J.md | `1216-024405-3218716` after J3c | - | see J.md |
| J3f | see J.md | `1216-031701-3593974` after J3c,JB | - | see J.md |
| J3g | see J.md | `1216-064028-4082854` after J3e,RC.4 | - | see J.md |
| J3h | see J.md | `1216-061527-3361895` after J3f,V7b | - | see J.md |
| J3i | see J.md | `1216-101004-1196658` after J3h,J3g,RC.5 | - | see J.md |
| JB | see J.md | `1216-060025-2822743` after L,J2,J2b,J2c,J2d,J | - | see J.md |
| Ji | see J.md | `1216-060748-3104391` after RC,JB | - | see J.md |
| K | handoff written | `1216-063854-4058504` (NOT QUEUED) | yes | Fix the Int32Prelude typeIdOf parity (above); submit as KQ.2 --next or fold into KX; then submit KX --after KB |
| K2 | see K.md | `1216-063853-4058125` (NOT QUEUED) | - | see K.md |
| KB | see K.md | `1216-111852-3646127` after KS,KQ | - | see K.md |
| KC | see K.md | `1216-104420-2469330` | - | see K.md |
| KD | see K.md | `1216-112043-3685448` after RC.27,KB | - | see K.md |
| KN | see K.md | `1216-105136-2714131` | - | see K.md |
| KP | see K.md | `1216-071500-1371899` (NOT QUEUED) | - | see K.md |
| KQ | see K.md | `1216-083122-3473358` after KP,KV | - | see K.md |
| KS | see K.md | `1216-082836-3360084` after KV | - | see K.md |
| KV | see K.md | `1216-082558-3284827` (NOT QUEUED) after KU | - | see K.md |
| Kdoc | see K.md | - | - | see K.md |
| L | handoff written | - | yes | Bug #1 as above: debug run, then A/B, then fix, then LU resubmit (`w rebase` first). |
| LS | see L.md | `1216-035554-4002183` (NOT QUEUED) after L | - | see L.md |
| LU | see L.md | `1215-005801-650910` (NOT QUEUED) after T,L; `1216-054257-1893932` (NOT QUEUED) after L,LS | - | see L.md |
| LX | see L.md | `1215-013327-1058265` (NOT QUEUED) after L | - | see L.md |
| LY | see L.md | `1216-063829-4051722` after L | - | see L.md |
| M | handoff written | - | yes | Resubmit M2 with the OVMF fix: `w selftest M2 overlay/M2 --after M` with the tests in NOTES, then |
| M2 | see M.md | `1216-044614-682714` after L | - | see M.md |
| M3 | see M.md | `1216-023816-3186827` after M2 | - | see M.md |
| M4 | see M.md | `1216-031712-3597233` after M3,U4 | - | see M.md |
| N2 | handoff written | `1216-102300-1708653` (NOT QUEUED) after L | yes | Fix open bug 1 in overlay/set5 (ndtest link wait), w rebase to the current baseline, selftest the 5 claims, |
| N2.2 | see N2.md | `1216-053208-1671595` after N2 | - | see N2.md |
| N2.4 | see N2.md | `1216-102652-1875334` | - | see N2.md |
| P | handoff written | - | yes | Selftest and submit p2-fix-only as P (claims in overlay/NOTES.txt); give L the id. |
| Q | handoff written | - | yes | Resubmit Q3 from `handoff/Q/Q3-overlay` (rebuild the full intel-hda.c from the |
| Q3 | see Q.md | `1216-085904-4056412` (NOT QUEUED) after Q2 | - | see Q.md |
| Q4 | see Q.md | `1215-210329-2494905` after Q3 | - | see Q.md |
| Q5 | see Q.md | `1216-040048-4030603` after A2 | - | see Q.md |
| Q5.2 | see Q.md | `1216-051222-983337` after Q5 | - | see Q.md |
| R | handoff written | `1216-030001-3420877` after JB | - | Check wave 1216-114008's final state in `.cache/wave/waves/1216-114008/progress.txt`. Keep the daemon held until the queue owners are back. |
| R3 | see R.md | `1216-082308-3220324` after R2 | - | see R.md |
| R4 | see R.md | `1216-085052-3855731` | - | see R.md |
| RB2 | handoff written | `1216-105958-2912842` after RC.27,RB4.2 | yes | Watch RB2, RB2.2 and RC.33 land. If RB2.2 fails in a wave, use its claim log (`.cache/wave/waves/<wave>/.../claim_RB2.2_0.log`; it prints the COM1 lin... |
| RB2.2 | see RB2.md | `1216-110658-3146820` after RB2,RB3.5,RB3.9,RB3.11 | - | see RB2.md |
| RB3 | handoff written | `1216-072330-1526379` (NOT QUEUED) after RB7.5 | yes | When RC.29 is pending: queue RB3.6 (overlay patch), send id to Z. |
| RB3.11 | see RB3.md | `1216-110454-3019675` after RB3.8 | - | see RB3.md |
| RB3.2 | see RB3.md | `1216-085645-4013542` after RC.13,RC.24,RB3 | - | see RB3.md |
| RB3.3 | see RB3.md | `1216-095424-808975` after RB3.2,RC.16 | - | see RB3.md |
| RB3.4 | see RB3.md | `1216-103828-2201449` after RB3.3,RC.22,RB7.9 | - | see RB3.md |
| RB3.5 | see RB3.md | `1216-104456-2486264` after RB3.4 | - | see RB3.md |
| RB3.7 | see RB3.md | `1216-104537-2509315` after RB3.5 | - | see RB3.md |
| RB3.8 | see RB3.md | `1216-105140-2715565` after RC.28,RB3.9,RB6.hb | - | see RB3.md |
| RB3.9 | see RB3.md | `1216-105101-2696002` after RB3.7 | - | see RB3.md |
| RB4 | no .md | `1216-063259-3958844` (NOT QUEUED) | - | - |
| RB4.2 | no .md | `1216-080208-2561596` after RB4,RC.7 | - | - |
| RB6 | handoff written | `1216-071237-1351443` (NOT QUEUED) | - | Watch RB6.hb, then RB6.hb.2 and RB6.hb.3, through the gate. If one fails, fix it, run `w selftest`, then `w submit <track> <overlay> --replace` with t... |
| RB6.hb | see RB6.md | `1216-104515-2471915` | - | see RB6.md |
| RB6.hb.2 | see RB6.md | `1216-104621-2499666` after RC.30,RB6.hb | - | see RB6.md |
| RB6.hb.3 | see RB6.md | `1216-104919-2624833` after RC.23,RB6.hb.2 | - | see RB6.md |
| RB7.10 | no .md | `1216-081738-3068307` after RB7.6,KV | - | - |
| RB7.11 | no .md | `1216-103247-2060579` after RB7.9 | - | - |
| RB7.12 | no .md | `1216-085953-4068880` after KS,RB7.10,RC.24 | - | - |
| RB7.13 | no .md | `1216-101028-1202892` after RC.21,RB7.9 | - | - |
| RB7.2 | no .md | `1216-055912-2808519` after RC.4,L,M2,P,V6,RB7 | - | - |
| RB7.3 | no .md | `1216-062142-3453454` after RB7.2 | - | - |
| RB7.6 | no .md | `1216-073159-1607025` after RB7.5,RB3 | - | - |
| RB8 | handoff written | `1216-102248-1703088` after RB7.9 | yes | Selftest + submit pb (descs/run_pb.sh). Tell M the id (M7a chains after it). |
| RB8.s5 | see RB8.md | `1216-102741-1889465` after RB7.13 | - | see RB8.md |
| RB8.vec | see RB8.md | `1216-094556-658905` after RC.22 | - | see RB8.md |
| RC | handoff written | - | yes | see the .md |
| RC.12 | see RC.md | `1216-071840-1488613` after RC.7 | - | see RC.md |
| RC.17 | see RC.md | `1216-080546-2721111` (NOT QUEUED) after RC.11 | - | see RC.md |
| RC.22 | see RC.md | `1216-103716-2168102` (NOT QUEUED) after RC.21,RB5,RB7.4,RB7.7,RB7.9 | - | see RC.md |
| RC.23 | see RC.md | `1216-090140-4096326` after RC.22,RC.17 | - | see RC.md |
| RC.24 | see RC.md | `1216-085310-3948045` after RC.12 | - | see RC.md |
| RC.25 | see RC.md | `1216-090139-4096125` after RC.22 | - | see RC.md |
| RC.26 | see RC.md | `1216-090233-4131378` after RC.25 | - | see RC.md |
| RC.27 | see RC.md | `1216-101700-1500297` after RC.24 | - | see RC.md |
| RC.28 | see RC.md | `1216-103851-2216723` after RC.22,RB3.2 | - | see RC.md |
| RC.30 | see RC.md | `1216-104211-2398994` after RC.28,RB5 | - | see RC.md |
| RC.32 | see RC.md | `1216-103956-2327863` after RC.27 | - | see RC.md |
| RC.33 | see RC.md | `1216-111325-3506896` after RC.32 | - | see RC.md |
| RC.7 | see RC.md | `1216-064108-12465` (NOT QUEUED) after RC.6 | - | see RC.md |
| T | handoff written | - | yes | Rebuild T.2d's selftest: --replace --after AP2,RC.22 (drop landed T/Tb), check composed os/files.txt order, run the |
| T.2 | see T.md | `1216-070331-1081387` after T,AP2,RC | - | see T.md |
| U4 | no .md | `1215-212644-2719238` after V3 | - | - |
| V | handoff written | - | yes | Resubmit V6 from overlay/V6-rejected (rebase, `w selftest V6 ...`, then `w submit`, same claims). |
| V10 | see V.md | `1216-101005-1196937` after RC.4,V6,RB7.2,U4 | - | see V.md |
| V3 | see V.md | `1216-102022-1660170` | - | see V.md |
| V4 | see V.md | `1216-102300-1708973` after M2,V3 | - | see V.md |
| V5 | see V.md | `1215-212214-2661031` after V4 | - | see V.md |
| V6 | see V.md | `1216-043551-530184` (NOT QUEUED) | - | see V.md |
| V6a | see V.md | `1216-040850-64510` after P,V6 | - | see V.md |
| V7 | see V.md | `1216-034938-3969131` after V5,Kdoc | - | see V.md |
| V7b | see V.md | `1216-060932-3133688` after V7 | - | see V.md |
| V9 | see V.md | `1216-043549-529935` | - | see V.md |
| W | handoff written | `1216-054420-1932601` (NOT QUEUED) | yes | Resubmit W-verdict (docs/handoff/W/sets/1216-054420-1932601 or overlay/W-verdict) with claim `bash fakeusb/harness/wave_test.sh`. |
| W.2 | see W.md | `1216-054437-1938249` (NOT QUEUED) after LU,W | - | see W.md |
| W.3 | see W.md | `1216-102557-1860294` (NOT QUEUED) after W.2,RC.22 | - | see W.md |
| WF | handoff written | - | yes | Watch WF1, WF2, WFk land; if a WF selftest goes red, fix or withdraw at once. |
| WF1 | see WF.md | `1216-062216-3466785` after N2,V7,X | - | see WF.md |
| WF2 | see WF.md | `1216-063747-4035537` after WF1,X2 | - | see WF.md |
| WFk | see WF.md | `1216-104625-2534438` after RC.28 | - | see WF.md |
| X | handoff written | `1216-025055-3313577` | yes | Build `handoff/X/overlay/fakewifi/Native` with `tools/build/dn publish -c Release -r linux-x64 -o out -nodeReuse:false`, then fix any compile error in... |
| X.2 | see X.md | `1216-052908-1447631` after X2.3,X | - | see X.md |
| X.3 | see X.md | `1216-052937-1462278` after X.2 | - | see X.md |
| X.4 | see X.md | `1216-053247-1684768` after X.3 | - | see X.md |
| X.5 | see X.md | `1216-054021-1838882` after X.4 | - | see X.md |
| X.6 | see X.md | `1216-054538-1959585` after X.5 | - | see X.md |
| X2 | handoff written | `1216-101053-1217150` after X | yes | Fix bug 1 (answer legacy cid 0x06, correct the ROM/RAM wording). Rerun `TESTS="probe up wowlan" MODEL_ARGS=--verbose`. Expect in model.log: |
| X2.2 | see X2.md | `1216-042804-364961` after X2 | - | see X2.md |
| X2.3 | see X2.md | `1216-052856-1398815` after X2.2 | - | see X2.md |
| X2.4 | see X2.md | `1216-052904-1432970` after X2.3 | - | see X2.md |
| X2.5 | see X2.md | `1216-053116-1576932` after X2.4 | - | see X2.md |
| X2.6 | see X2.md | `1216-053224-1677034` after X2.5 | - | see X2.md |
| Z | handoff written | `1216-051710-1035662` | yes | Re-run overlay/r22/run.sh (B_PRIORITY=rbt). It selftests and submits Z.3, then Z.5, then Z.7 with --replace on |
| Z.2 | see Z.md | `1216-051716-1038342` after Z | - | see Z.md |
| Z.3 | see Z.md | `1216-055112-2410310` after RC.2,Z.2 | - | see Z.md |
| Z.4 | see Z.md | `1216-062127-3445500` after RC.4,Z.3 | - | see Z.md |
| Z.5 | see Z.md | `1216-062629-3806425` after P,RC.3,Z.4 | - | see Z.md |
| Z.6 | see Z.md | `1216-070311-1053054` after Z.5 | - | see Z.md |
| Z.7 | see Z.md | `1216-080147-2554035` after JB,Z.6 | - | see Z.md |


## Wind-down state (2026-12-16 ~12:00)

- The wave daemon is held (`w hold`); `w resume` restarts it. The last two waves landed nothing: 1216-111229 rejected 20 sets
  "unattributable together" (exported here as NOT QUEUED: K, K2, KP, KV, LS, LU, N2 set 5, Q3, RB3, RB4, RB6, RC.7, RC.17, RC.22, V6,
  W, W.2, W.3, ...); 1216-114008's gate failed the OS EFI build (0/114) and was stopped while bisecting.
- 154 sets are pending, 20 not queued. Sets held in the merge queue (`.cache/wave/mq-hold.txt`): the RC.22 flag-day holds (A5 A6 C.3
  I3.2 J2f.5 Ji T.2 WFk Z.3 Z.5 Z.7: resubmit --after RC.22) and M2 (CULPRIT: release when M2's resubmit is pending).
- Urgent first steps named by the tracks: resubmit V6 (V6a, V10, V11, V13, V8 chain on it), N2 set 5 (I and I3 chain on it; longer link
  wait in ndtest.fs), RC.22 (flag day for many sets); A's analog claims need R5 (B_SOCK_DIR socket paths) or A-sockfix; Ji's pending set
  is stale after RC.22 (replacement in J/overlay); L's USB HID stall is open (L.md); R's VM admission stall is open (R.md).
- Not captured (binary rules): PNG goldens of J2b and JB (regenerate with UPDATE_GOLDEN=1), E's screen.mp4s, P's compiled cpu.aml
  (source cpu.asl is in P/overlay), firmware. Included by ruling: G4h's 42 gen125 corpus .bin test kernels (same kind as corpus/gen/).
  C/1216-041002's changes.diff is truncated at 1 MiB (its files/ copy is complete).
