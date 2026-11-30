using Mono.Cecil;

// These are patch-time tools only; emitted helpers live in their original Terraria types.
static class VanillaPerformancePatch
{
    public static void Apply(ModuleDefinition module)
    {
        Common.Require(module.Assembly.Name.Name == "Terraria", "expected the Terraria module");
        VanillaTextCachePatch.Apply(module);
        VanillaSectionFramingPatch.Apply(module);
        VanillaDustSlotPatch.Apply(module);
        VanillaSoundSetterPatch.Apply(module);
        VanillaSoundCollectorPatch.Apply(module);
        VanillaAmbientWindPatch.Apply(module);
        VanillaPylonMapPatch.Apply(module);
    }
}
