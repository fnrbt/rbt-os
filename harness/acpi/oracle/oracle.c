/*
 * trackP ACPI oracle: ACPICA (patched acpiexec build) that loads tables,
 * initializes the namespace in a fixed, documented order, and prints a
 * canonical dump that the fsc AML interpreter reproduces line for line.
 *
 * Hardware model (identical in both): every OperationRegion access goes to a
 * sparse byte store keyed by (space id, byte address), initially 0, writes
 * persist. Sleep/Stall are no-ops, Timer is a counter, While loops abort
 * after ORACLE_MAX_LOOP iterations.
 *
 * Init order: load DSDT then SSDTs (module-level code runs at load);
 * \_INI; \_SB._INI; _REG(space,1) for spaces 0,1,2,3,8,9 (namespace walk
 * order per space); device _STA/_INI walk (ACPICA rules).
 */
#include "aecommon.h"
#include "acnamesp.h"
#include "acevents.h"
#define _COMPONENT ACPI_TOOLS
ACPI_MODULE_NAME ("oracle")
void OracleRunRegs (void);
int OracleMain (ACPI_NEW_TABLE_DESC **ListHeadP);

#define ORACLE_MAX_LOOP 0xFFFF
UINT64 OracleTimer = 0;

/* ---- sparse byte store ---------------------------------------------- */
typedef struct obyte { UINT64 key; UINT8 val; struct obyte *next; } OBYTE;
#define OHASH 65536
static OBYTE *OStore[OHASH];

static UINT64 OKey (UINT8 space, UINT64 addr) { return ((UINT64) space << 56) ^ addr; }
static OBYTE *OFind (UINT64 key, int create)
{
    UINT32 h = (UINT32) ((key * 0x9E3779B97F4A7C15ULL) >> 48) & (OHASH - 1);
    OBYTE *b;
    for (b = OStore[h]; b; b = b->next) if (b->key == key) return b;
    if (!create) return NULL;
    b = calloc (1, sizeof (OBYTE)); b->key = key; b->next = OStore[h]; OStore[h] = b;
    return b;
}

typedef struct { ACPI_CONNECTION_INFO Ci; UINT8 Space; } OCTX;
static OCTX OracleCtx[6];

static ACPI_STATUS
OracleRegionHandler (UINT32 Function, ACPI_PHYSICAL_ADDRESS Address, UINT32 BitWidth,
    UINT64 *Value, void *HandlerContext, void *RegionContext)
{
    /* context = OCTX (first member ACPI_CONNECTION_INFO, which ACPICA fills
       in for GPIO/GenericSerialBus fields) */
    UINT32 bytes = (BitWidth + 7) / 8, i;
    UINT8 space = ((OCTX *) HandlerContext)->Space;
    UINT8 *p = (UINT8 *) Value;
    if (space == ACPI_ADR_SPACE_GSBUS || space == ACPI_ADR_SPACE_SMBUS)
        return AE_SUPPORT;
    /* wider than 64 bits (EC fields): Value points at a byte buffer */
    if ((Function & ACPI_IO_MASK) == ACPI_READ)
    {
        if (bytes <= 8)
        {
            UINT64 v = 0;
            for (i = 0; i < bytes; i++)
            {
                OBYTE *b = OFind (OKey (space, Address + i), 0);
                if (b) v |= ((UINT64) b->val) << (8 * i);
            }
            *Value = v;
        }
        else
            for (i = 0; i < bytes; i++)
            {
                OBYTE *b = OFind (OKey (space, Address + i), 0);
                p[i] = b ? b->val : 0;
            }
    }
    else
    {
        for (i = 0; i < bytes; i++)
            OFind (OKey (space, Address + i), 1)->val = bytes <= 8 ? (UINT8) (*Value >> (8 * i)) : p[i];
    }
    return AE_OK;
}

static ACPI_STATUS
OracleRegionSetup (ACPI_HANDLE RegionHandle, UINT32 Function, void *HandlerContext, void **RegionContext)
{
    *RegionContext = NULL;
    return AE_OK;
}

static const UINT8 OracleSpaces[] = { 0, 1, 2, 3, 8, 9 };

/* called from the patched AcpiNsInitializeDevices after \_SB._INI */
void OracleRunRegs (void)
{
    UINT32 i;
    (void) AcpiUtAcquireMutex (ACPI_MTX_NAMESPACE);
    for (i = 0; i < sizeof (OracleSpaces); i++)
        AcpiEvExecuteRegMethods (AcpiGbl_RootNode, OracleSpaces[i], ACPI_REG_CONNECT);
    (void) AcpiUtReleaseMutex (ACPI_MTX_NAMESPACE);
}

/* ---- canonical printing --------------------------------------------- */
static void OPath (ACPI_HANDLE h)
{
    char buf[512];
    ACPI_BUFFER b = { sizeof (buf), buf };
    if (ACPI_SUCCESS (AcpiGetName (h, ACPI_FULL_PATHNAME, &b))) printf ("%s", buf);
    else printf ("?");
}

static void OValue (ACPI_OBJECT *o, int depth)
{
    UINT32 i;
    if (!o) { printf ("NULL"); return; }
    switch (o->Type)
    {
    case ACPI_TYPE_INTEGER: printf ("0x%llX", (unsigned long long) o->Integer.Value); break;
    case ACPI_TYPE_STRING:
        printf ("\"");
        for (i = 0; i < o->String.Length; i++)
        {
            unsigned char c = o->String.Pointer[i];
            if (c >= 0x20 && c < 0x7F && c != '"' && c != '\\') putchar (c); else printf ("\\x%02X", c);
        }
        printf ("\"");
        break;
    case ACPI_TYPE_BUFFER:
        printf ("{%X:", o->Buffer.Length);
        for (i = 0; i < o->Buffer.Length; i++) printf ("%s%02X", i ? " " : "", o->Buffer.Pointer[i]);
        printf ("}");
        break;
    case ACPI_TYPE_PACKAGE:
        printf ("[");
        for (i = 0; i < o->Package.Count; i++) { if (i) printf (", "); OValue (&o->Package.Elements[i], depth + 1); }
        printf ("]");
        break;
    case ACPI_TYPE_LOCAL_REFERENCE:
        printf ("REF("); if (o->Reference.Handle) OPath (o->Reference.Handle); printf (")");
        break;
    case ACPI_TYPE_ANY: printf ("NULL"); break;
    default: printf ("T%u", o->Type); break;
    }
}

static ACPI_HANDLE OChild (ACPI_HANDLE dev, const char *name)
{
    ACPI_HANDLE h;
    if (ACPI_SUCCESS (AcpiGetHandle (dev, (char *) name, &h))) return h;
    return NULL;
}

/* evaluate dev.name, print " key=value" ("-" when absent, ERR on failure) */
static ACPI_OBJECT *OEval (ACPI_HANDLE dev, const char *name, const char *key, ACPI_BUFFER *keep)
{
    ACPI_BUFFER b = { ACPI_ALLOCATE_BUFFER, NULL };
    ACPI_STATUS s;
    if (!OChild (dev, name)) { if (key) printf (" %s=-", key); return NULL; }
    s = AcpiEvaluateObject (dev, (char *) name, NULL, &b);
    if (ACPI_FAILURE (s)) { if (key) printf (" %s=ERR", key); return NULL; }
    if (key) { printf (" %s=", key); OValue (b.Pointer, 0); }
    if (keep) { *keep = b; return b.Pointer; }
    AcpiOsFree (b.Pointer);
    return NULL;
}

static int OType (ACPI_NAMESPACE_NODE *n)
{
    int t = n->Type;
    if (t == ACPI_TYPE_LOCAL_REGION_FIELD || t == ACPI_TYPE_LOCAL_BANK_FIELD || t == ACPI_TYPE_LOCAL_INDEX_FIELD) return 5;
    if (t == ACPI_TYPE_LOCAL_SCOPE) return 0;
    if (t == ACPI_TYPE_LOCAL_ALIAS || t == ACPI_TYPE_LOCAL_METHOD_ALIAS)
    {
        ACPI_NAMESPACE_NODE *tn = ACPI_CAST_PTR (ACPI_NAMESPACE_NODE, n->Object);
        return tn ? OType (tn) : 0;
    }
    return t;
}

static ACPI_STATUS ONsCb (ACPI_HANDLE h, UINT32 level, void *ctx, void **ret)
{
    ACPI_NAMESPACE_NODE *n = h;
    int t = OType (n);
    printf ("@NS "); OPath (h); printf (" %d", t);
    if (t >= 1 && t <= 4 && n->Type != ACPI_TYPE_LOCAL_ALIAS)
    {
        ACPI_BUFFER b = { ACPI_ALLOCATE_BUFFER, NULL };
        if (ACPI_SUCCESS (AcpiEvaluateObject (h, NULL, NULL, &b))) { printf (" "); OValue (b.Pointer, 0); AcpiOsFree (b.Pointer); }
        else printf (" ERR");
    }
    printf ("\n");
    return AE_OK;
}

static void OPrintSrc (ACPI_RESOURCE_SOURCE *s)
{
    printf (" src=");
    if (s->StringLength && s->StringPtr) printf ("%s", s->StringPtr); else printf ("-");
    printf (" srcidx=%u", s->StringLength ? s->Index : 0);
}

static void OAddrCommon (ACPI_RESOURCE_ADDRESS *a)
{
    printf (" rtype=%u pc=%u dec=%u minf=%u maxf=%u", a->ResourceType, a->ProducerConsumer, a->Decode,
        a->MinAddressFixed, a->MaxAddressFixed);
    if (a->ResourceType == ACPI_MEMORY_RANGE)
        printf (" wp=%u cache=%u range=%u xl=%u", a->Info.Mem.WriteProtect, a->Info.Mem.Caching,
            a->Info.Mem.RangeType, a->Info.Mem.Translation);
    else if (a->ResourceType == ACPI_IO_RANGE)
        printf (" range=%u xl=%u xlt=%u", a->Info.Io.RangeType, a->Info.Io.Translation, a->Info.Io.TranslationType);
    else
        printf (" tflags=0x%X", a->Info.TypeSpecific);
}

static ACPI_STATUS OResCb (ACPI_RESOURCE *r, void *ctx)
{
    UINT32 i;
    printf ("@RES "); OPath (ctx); printf (" ");
    switch (r->Type)
    {
    case ACPI_RESOURCE_TYPE_IRQ:
        printf ("IRQ len=%u trig=%u pol=%u share=%u wake=%u irqs=", r->Data.Irq.DescriptorLength,
            r->Data.Irq.Triggering, r->Data.Irq.Polarity, r->Data.Irq.Shareable, r->Data.Irq.WakeCapable);
        for (i = 0; i < r->Data.Irq.InterruptCount; i++) printf ("%s%u", i ? "," : "", r->Data.Irq.Interrupts[i]);
        break;
    case ACPI_RESOURCE_TYPE_DMA:
        printf ("DMA type=%u bm=%u xfer=%u chans=", r->Data.Dma.Type, r->Data.Dma.BusMaster, r->Data.Dma.Transfer);
        for (i = 0; i < r->Data.Dma.ChannelCount; i++) printf ("%s%u", i ? "," : "", r->Data.Dma.Channels[i]);
        break;
    case ACPI_RESOURCE_TYPE_START_DEPENDENT:
        printf ("STARTDEP len=%u compat=%u perf=%u", r->Data.StartDpf.DescriptorLength,
            r->Data.StartDpf.CompatibilityPriority, r->Data.StartDpf.PerformanceRobustness);
        break;
    case ACPI_RESOURCE_TYPE_END_DEPENDENT: printf ("ENDDEP"); break;
    case ACPI_RESOURCE_TYPE_IO:
        printf ("IO dec=%u min=0x%X max=0x%X align=0x%X len=0x%X", r->Data.Io.IoDecode, r->Data.Io.Minimum,
            r->Data.Io.Maximum, r->Data.Io.Alignment, r->Data.Io.AddressLength);
        break;
    case ACPI_RESOURCE_TYPE_FIXED_IO:
        printf ("FIXIO addr=0x%X len=0x%X", r->Data.FixedIo.Address, r->Data.FixedIo.AddressLength);
        break;
    case ACPI_RESOURCE_TYPE_VENDOR:
        printf ("VENDOR len=%u", r->Data.Vendor.ByteLength);
        break;
    case ACPI_RESOURCE_TYPE_MEMORY24:
        printf ("MEM24 wp=%u min=0x%X max=0x%X align=0x%X len=0x%X", r->Data.Memory24.WriteProtect,
            r->Data.Memory24.Minimum, r->Data.Memory24.Maximum, r->Data.Memory24.Alignment, r->Data.Memory24.AddressLength);
        break;
    case ACPI_RESOURCE_TYPE_MEMORY32:
        printf ("MEM32 wp=%u min=0x%X max=0x%X align=0x%X len=0x%X", r->Data.Memory32.WriteProtect,
            r->Data.Memory32.Minimum, r->Data.Memory32.Maximum, r->Data.Memory32.Alignment, r->Data.Memory32.AddressLength);
        break;
    case ACPI_RESOURCE_TYPE_FIXED_MEMORY32:
        printf ("FIXMEM32 wp=%u addr=0x%X len=0x%X", r->Data.FixedMemory32.WriteProtect,
            r->Data.FixedMemory32.Address, r->Data.FixedMemory32.AddressLength);
        break;
    case ACPI_RESOURCE_TYPE_ADDRESS16:
        printf ("ADDR16"); OAddrCommon ((ACPI_RESOURCE_ADDRESS *) &r->Data);
        printf (" gran=0x%X min=0x%X max=0x%X xlo=0x%X len=0x%X", r->Data.Address16.Address.Granularity,
            r->Data.Address16.Address.Minimum, r->Data.Address16.Address.Maximum,
            r->Data.Address16.Address.TranslationOffset, r->Data.Address16.Address.AddressLength);
        OPrintSrc (&r->Data.Address16.ResourceSource);
        break;
    case ACPI_RESOURCE_TYPE_ADDRESS32:
        printf ("ADDR32"); OAddrCommon ((ACPI_RESOURCE_ADDRESS *) &r->Data);
        printf (" gran=0x%X min=0x%X max=0x%X xlo=0x%X len=0x%X", r->Data.Address32.Address.Granularity,
            r->Data.Address32.Address.Minimum, r->Data.Address32.Address.Maximum,
            r->Data.Address32.Address.TranslationOffset, r->Data.Address32.Address.AddressLength);
        OPrintSrc (&r->Data.Address32.ResourceSource);
        break;
    case ACPI_RESOURCE_TYPE_ADDRESS64:
        printf ("ADDR64"); OAddrCommon ((ACPI_RESOURCE_ADDRESS *) &r->Data);
        printf (" gran=0x%llX min=0x%llX max=0x%llX xlo=0x%llX len=0x%llX",
            (unsigned long long) r->Data.Address64.Address.Granularity,
            (unsigned long long) r->Data.Address64.Address.Minimum, (unsigned long long) r->Data.Address64.Address.Maximum,
            (unsigned long long) r->Data.Address64.Address.TranslationOffset,
            (unsigned long long) r->Data.Address64.Address.AddressLength);
        OPrintSrc (&r->Data.Address64.ResourceSource);
        break;
    case ACPI_RESOURCE_TYPE_EXTENDED_ADDRESS64:
        printf ("XADDR64"); OAddrCommon ((ACPI_RESOURCE_ADDRESS *) &r->Data);
        printf (" gran=0x%llX min=0x%llX max=0x%llX xlo=0x%llX len=0x%llX ts=0x%llX",
            (unsigned long long) r->Data.ExtAddress64.Address.Granularity,
            (unsigned long long) r->Data.ExtAddress64.Address.Minimum, (unsigned long long) r->Data.ExtAddress64.Address.Maximum,
            (unsigned long long) r->Data.ExtAddress64.Address.TranslationOffset,
            (unsigned long long) r->Data.ExtAddress64.Address.AddressLength,
            (unsigned long long) r->Data.ExtAddress64.TypeSpecific);
        break;
    case ACPI_RESOURCE_TYPE_EXTENDED_IRQ:
        printf ("XIRQ pc=%u trig=%u pol=%u share=%u wake=%u", r->Data.ExtendedIrq.ProducerConsumer,
            r->Data.ExtendedIrq.Triggering, r->Data.ExtendedIrq.Polarity, r->Data.ExtendedIrq.Shareable,
            r->Data.ExtendedIrq.WakeCapable);
        OPrintSrc (&r->Data.ExtendedIrq.ResourceSource);
        printf (" irqs=");
        for (i = 0; i < r->Data.ExtendedIrq.InterruptCount; i++) printf ("%s%u", i ? "," : "", r->Data.ExtendedIrq.Interrupts[i]);
        break;
    case ACPI_RESOURCE_TYPE_GENERIC_REGISTER:
        printf ("GENREG space=%u bw=%u bo=%u as=%u addr=0x%llX", r->Data.GenericReg.SpaceId, r->Data.GenericReg.BitWidth,
            r->Data.GenericReg.BitOffset, r->Data.GenericReg.AccessSize, (unsigned long long) r->Data.GenericReg.Address);
        break;
    case ACPI_RESOURCE_TYPE_GPIO:
        printf ("GPIO rev=%u ct=%u pc=%u pincfg=%u share=%u wake=%u iores=%u trig=%u pol=%u drive=%u deb=%u",
            r->Data.Gpio.RevisionId, r->Data.Gpio.ConnectionType, r->Data.Gpio.ProducerConsumer, r->Data.Gpio.PinConfig,
            r->Data.Gpio.Shareable, r->Data.Gpio.WakeCapable, r->Data.Gpio.IoRestriction, r->Data.Gpio.Triggering,
            r->Data.Gpio.Polarity, r->Data.Gpio.DriveStrength, r->Data.Gpio.DebounceTimeout);
        OPrintSrc (&r->Data.Gpio.ResourceSource);
        printf (" vlen=%u pins=", r->Data.Gpio.VendorLength);
        for (i = 0; i < r->Data.Gpio.PinTableLength; i++) printf ("%s%u", i ? "," : "", r->Data.Gpio.PinTable[i]);
        break;
    case ACPI_RESOURCE_TYPE_FIXED_DMA:
        printf ("FIXDMA req=%u chan=%u width=%u", r->Data.FixedDma.RequestLines, r->Data.FixedDma.Channels, r->Data.FixedDma.Width);
        break;
    case ACPI_RESOURCE_TYPE_SERIAL_BUS:
    {
        ACPI_RESOURCE_COMMON_SERIALBUS *c = &r->Data.CommonSerialBus;
        printf ("SERIAL type=%u rev=%u pc=%u slave=%u share=%u trev=%u vlen=%u", c->Type, c->RevisionId,
            c->ProducerConsumer, c->SlaveMode, c->ConnectionSharing, c->TypeRevisionId, c->VendorLength);
        OPrintSrc (&c->ResourceSource);
        if (c->Type == ACPI_RESOURCE_SERIAL_TYPE_I2C)
            printf (" mode=%u addr=0x%X speed=%u", r->Data.I2cSerialBus.AccessMode,
                r->Data.I2cSerialBus.SlaveAddress, r->Data.I2cSerialBus.ConnectionSpeed);
        else if (c->Type == ACPI_RESOURCE_SERIAL_TYPE_SPI)
            printf (" wire=%u dpol=%u bits=%u phase=%u cpol=%u sel=%u speed=%u", r->Data.SpiSerialBus.WireMode,
                r->Data.SpiSerialBus.DevicePolarity, r->Data.SpiSerialBus.DataBitLength, r->Data.SpiSerialBus.ClockPhase,
                r->Data.SpiSerialBus.ClockPolarity, r->Data.SpiSerialBus.DeviceSelection, r->Data.SpiSerialBus.ConnectionSpeed);
        else if (c->Type == ACPI_RESOURCE_SERIAL_TYPE_UART)
            printf (" endian=%u bits=%u stop=%u flow=%u parity=%u lines=0x%X rx=%u tx=%u baud=%u", r->Data.UartSerialBus.Endian,
                r->Data.UartSerialBus.DataBits, r->Data.UartSerialBus.StopBits, r->Data.UartSerialBus.FlowControl,
                r->Data.UartSerialBus.Parity, r->Data.UartSerialBus.LinesEnabled, r->Data.UartSerialBus.RxFifoSize,
                r->Data.UartSerialBus.TxFifoSize, r->Data.UartSerialBus.DefaultBaudRate);
        break;
    }
    case ACPI_RESOURCE_TYPE_END_TAG: printf ("END"); break;
    default: printf ("UNK type=%u", r->Type); break;
    }
    printf ("\n");
    return AE_OK;
}

static int ODevType (int t)
{
    return t == ACPI_TYPE_DEVICE || t == ACPI_TYPE_PROCESSOR || t == ACPI_TYPE_THERMAL || t == ACPI_TYPE_POWER;
}

static void ODumpPower (ACPI_HANDLE h, const char *name)
{
    if (!OChild (h, name)) return;
    printf ("@%s ", name + 1);
    OPath (h);
    OEval (h, name, "v", NULL);
    printf ("\n");
}

static ACPI_STATUS ODevCb (ACPI_HANDLE h, UINT32 level, void *ctx, void **ret)
{
    ACPI_NAMESPACE_NODE *n = h;
    ACPI_BUFFER crs;
    ACPI_OBJECT *o;
    if (!ODevType (n->Type)) return AE_OK;
    printf ("@DEV "); OPath (h); printf (" %d", n->Type);
    OEval (h, "_STA", "sta", NULL);
    OEval (h, "_HID", "hid", NULL);
    OEval (h, "_CID", "cid", NULL);
    OEval (h, "_UID", "uid", NULL);
    OEval (h, "_ADR", "adr", NULL);
    printf ("\n");
    o = OEval (h, "_CRS", NULL, &crs);
    if (OChild (h, "_CRS"))
    {
        printf ("@CRS "); OPath (h); printf (" ");
        if (!o) printf ("ERR");
        else
        {
            OValue (o, 0);
            if (o->Type == ACPI_TYPE_BUFFER)
            {
                ACPI_RESOURCE *res = NULL;
                ACPI_STATUS s;
                printf ("\n");
                s = AcpiBufferToResource (o->Buffer.Pointer, (UINT16) o->Buffer.Length, &res);
                if (ACPI_SUCCESS (s) && res) { ACPI_RESOURCE *r = res; int k; for (k = 0; k < 256; k++) { OResCb (r, h); if (r->Type == ACPI_RESOURCE_TYPE_END_TAG || !r->Length) break; r = ACPI_NEXT_RESOURCE (r); } }
                else { printf ("@RES "); OPath (h); printf (" BAD"); }
                if (res) ACPI_FREE (res);
            }
        }
        printf ("\n");
        if (o) AcpiOsFree (o);
    }
    if (OChild (h, "_PRT")) { printf ("@PRT "); OPath (h); OEval (h, "_PRT", "prt", NULL); printf ("\n"); }
    if (n->Type == ACPI_TYPE_PROCESSOR || n->Type == ACPI_TYPE_DEVICE)
    {
        ODumpPower (h, "_CST");
        ODumpPower (h, "_PCT");
        ODumpPower (h, "_PSS");
        ODumpPower (h, "_PPC");
    }
    return AE_OK;
}

int OracleMain (ACPI_NEW_TABLE_DESC **ListHeadP)
{
    ACPI_STATUS Status;
    UINT32 i;
    static const char *sx[] = { "\\_S0_", "\\_S3_", "\\_S4_", "\\_S5_" };

    AcpiGbl_EnableAmlDebugObject = FALSE;
    AcpiDbgLevel &= ~ACPI_LV_DEBUG_OBJECT;
    AcpiGbl_DisableAutoRepair = getenv ("ORACLE_REPAIR") ? FALSE : TRUE;
    Status = AeBuildLocalTables (*ListHeadP);
    if (ACPI_FAILURE (Status)) return 1;
    Status = AeInstallTables ();
    if (ACPI_FAILURE (Status)) { printf ("@FATAL install\n"); return 1; }
    for (i = 0; i < sizeof (OracleSpaces); i++)
    {
        Status = AcpiInstallAddressSpaceHandlerNo_Reg (ACPI_ROOT_OBJECT, OracleSpaces[i],
            OracleRegionHandler, OracleRegionSetup, (OracleCtx[i].Space = OracleSpaces[i], (void *) &OracleCtx[i]));
        if (ACPI_FAILURE (Status)) printf ("@WARN handler %u %s\n", OracleSpaces[i], AcpiFormatException (Status));
    }
    Status = AcpiLoadTables ();
    if (ACPI_FAILURE (Status)) printf ("@WARN load %s\n", AcpiFormatException (Status));
    Status = AcpiEnableSubsystem (ACPI_NO_HANDLER_INIT | ACPI_NO_ACPI_ENABLE);
    if (ACPI_FAILURE (Status)) printf ("@WARN enable %s\n", AcpiFormatException (Status));
    Status = AcpiInitializeObjects (0);
    if (ACPI_FAILURE (Status)) printf ("@WARN initobj %s\n", AcpiFormatException (Status));
    fflush (stdout);
    printf ("@BEGIN\n");
    AcpiWalkNamespace (ACPI_TYPE_ANY, ACPI_ROOT_OBJECT, ACPI_UINT32_MAX, ONsCb, NULL, NULL, NULL);
    AcpiWalkNamespace (ACPI_TYPE_ANY, ACPI_ROOT_OBJECT, ACPI_UINT32_MAX, ODevCb, NULL, NULL, NULL);
    for (i = 0; i < 4; i++)
    {
        ACPI_HANDLE h = OChild (NULL, sx[i]);
        if (h) { printf ("@SX %s", sx[i]); OEval (NULL, sx[i], "v", NULL); printf ("\n"); }
    }
    printf ("@END\n");
    if (getenv ("EVAL"))
    {
        char list[4096], *tok;
        strncpy (list, getenv ("EVAL"), sizeof (list) - 1);
        list[sizeof (list) - 1] = 0;
        for (tok = strtok (list, ","); tok; tok = strtok (NULL, ","))
        {
            printf ("@EV %s", tok);
            OEval (NULL, tok, "v", NULL);
            printf ("\n");
        }
    }
    fflush (stdout);
    return 0;
}
