/* Mono ARM64 AOT encodes method addresses as link-time CALL26 displacements.
 * Placing these tables after all AOT metadata exceeds their +/-128 MiB range
 * for Terraria. Only AOT input tables move; code remains RX and tables remain R.
 * The build verifier rejects any table relocation other than R_AARCH64_CALL26.
 * build_tmod_modset_nro.py links the native archives BEFORE the AOT objects: ld lays out
 * .text in first-encounter order, so native code (libEGL, monosgen, ICU, SDL2) sits ahead
 * of the AOT .text and the span from the first AOT object to its table stays under the
 * CALL26 limit with ~11 MB of headroom instead of 1.2 MB.
 */
SECTIONS
{
    .mono_aot_method_tables (READONLY) : ALIGN(8)
    {
        *.dll.o(.data.rel.ro)
        *.exe.o(.data.rel.ro)
    } :rodata
}
INSERT BEFORE .rodata;
