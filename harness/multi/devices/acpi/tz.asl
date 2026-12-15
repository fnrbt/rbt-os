DefinitionBlock ("", "SSDT", 2, "FSCP", "THERMTST", 1)
{
    Scope (\_TZ)
    {
        Name (TVAL, 3132)
        ThermalZone (TZ00)
        {
            Method (_TMP, 0, Serialized) { Return (TVAL) }
            Method (_CRT, 0) { Return (3732) }
            Method (_HOT, 0) { Return (3682) }
            Name (_TZP, 0)
            Name (_STR, Unicode ("Test zone"))
        }
        ThermalZone (TZ01)
        {
            Method (_TMP, 0) { Return (Add (TVAL, 50)) }
            Method (_CRT, 0) { Return (3832) }
        }
    }
}
