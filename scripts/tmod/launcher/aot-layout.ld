/* AOT layout of the tModLoader NRO; replaces native/interpreter/aot-method-tables.ld here.
 *
 * Mono's ARM64 AOT encodes method addresses as link-time CALL26 displacements from each module's
 * method table to its code, which reach +/-128 MiB. The tables sit in the middle of the code:
 * every module's .text comes before them except tModLoader.dll's (the largest), which follows.
 * Each side has its own 128 MiB, instead of all AOT code sharing one. Ordinary calls across the
 * image get ld's range-extension veneers; table entries cannot (Mono decodes them), so a table
 * out of reach fails the link. READONLY keeps the code segment R+X: the inputs are .data.rel.ro.
 */
SECTIONS
{
    .mono_aot_method_tables (READONLY) : ALIGN(64)
    {
        *.dll.o(.data.rel.ro)
    } :code
    .mono_aot_tail_text : ALIGN(64)
    {
        *tModLoader.dll.o(.text .text.*)
        *tModLoader.dll-llvm.o(.text .text.*)
    } :code
}
INSERT AFTER .fini;
