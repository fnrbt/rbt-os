#pragma once

/* The boot owner starts this once before Win32k's RIT opens the devices.
 * The returned context and the class devices live until instance exit. */
BOOLEAN NTAPI RbtStartInput(ULONG width, ULONG height, PVOID *context);

/* A polling owner calls this at or below DISPATCH_LEVEL. At DISPATCH_LEVEL the
 * reader cannot run until the caller lowers IRQL, so lower it between events or
 * the queue can overflow. Owners must serialize their events. Zero is idle;
 * close is external (send focus-out before retiring the surface).
 * FALSE signals malformed/lost input or overflow; holds are released and
 * further input is muted until a fresh focus-in. */
BOOLEAN NTAPI RbtInput(PVOID context, ULONG scalar);
