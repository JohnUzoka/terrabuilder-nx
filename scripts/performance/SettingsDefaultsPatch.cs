using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Switch defaults for a config.json that does not set them yet: Quality Low, Background Off,
// Lighting White, Waves Off, Heat Distortion Off, Storm Effects Off, Tiles Sway in Wind Off.
// Main.LoadSettings reads each with Preferences.Get(key, ref value), which leaves the value
// unchanged when the key is absent, so these are assigned right after Configuration.Load.
// Saved choices still win. The Render Rate default (30 FPS + Extra Present) is set in
// PerformanceRuntimeTemplate.
internal static partial class ViewAndPacingPatch
{
    internal static void ApplySettingsDefaults(ModuleDefinition module)
    {
        var main = module.GetType("Terraria.Main") ?? throw new InvalidOperationException("Terraria.Main not found");
        var load = Method(main, "LoadSettings", "System.Void");
        var instructions = load.Body.Instructions;
        var loaded = Calls(load, PreferencesName, "Load").Single().Next;
        Require(loaded.OpCode == OpCodes.Pop, "unexpected native config load result");

        FieldDefinition ReadInto(string key, string field, MetadataType type)
        {
            var reads = instructions.Where(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == key).ToList();
            Require(reads.Count == 1 && reads[0].Next.OpCode == OpCodes.Ldsflda && reads[0].Next.Operand is FieldReference f
                && f.DeclaringType.FullName == main.FullName && f.Name == field
                && Calls(load, PreferencesName, "Get").Contains(reads[0].Next.Next)
                && instructions.IndexOf(reads[0]) > instructions.IndexOf(loaded),
                $"Main.LoadSettings does not read {key} into Main.{field}");
            return main.Fields.Single(x => x.Name == field && x.IsStatic && x.FieldType.MetadataType == type);
        }
        var quality = ReadInto("GraphicsQuality", "qaStyle", MetadataType.Int32);
        var background = ReadInto("BackgroundEnabled", "BackgroundEnabled", MetadataType.Boolean);
        var storm = ReadInto("UseStormEffect", "UseStormEffects", MetadataType.Boolean);
        var heat = ReadInto("UseHeatDistortion", "UseHeatDistortion", MetadataType.Boolean);
        var waves = ReadInto("WaveQuality", "WaveQuality", MetadataType.Int32);
        var sway = ReadInto("SettingsEnabled_TilesSwayInWind", "SettingsEnabled_TilesSwayInWind", MetadataType.Boolean);

        // LightingMode: value = Lighting.Mode; Get("LightingMode", ref value); Lighting.Mode = value.
        var lighting = instructions.Single(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "LightingMode");
        var getMode = Calls(load, "Terraria.Lighting", "get_Mode").Single();
        var setMode = Calls(load, "Terraria.Lighting", "set_Mode").Single();
        Require(instructions.IndexOf(loaded) < instructions.IndexOf(getMode) && instructions.IndexOf(getMode) < instructions.IndexOf(lighting)
            && instructions.IndexOf(lighting) < instructions.IndexOf(setMode), "unexpected Main.LoadSettings LightingMode read");

        const int QualityLow = 3, LightModeWhite = 0, WavesOff = 0;
        InsertAfter(load, loaded,
            Instruction.Create(OpCodes.Ldc_I4, QualityLow), Instruction.Create(OpCodes.Stsfld, quality),
            Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stsfld, background),
            Instruction.Create(OpCodes.Ldc_I4, LightModeWhite), Instruction.Create(OpCodes.Call, (MethodReference)setMode.Operand),
            Instruction.Create(OpCodes.Ldc_I4, WavesOff), Instruction.Create(OpCodes.Stsfld, waves),
            Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stsfld, heat),
            Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stsfld, storm),
            Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stsfld, sway));
        WidenBranches(load);
        Console.WriteLine("FIX settings defaults: Quality Low, Background Off, Lighting White, Waves/Heat Distortion/Storm Effects/Tile Sway Off unless config.json sets them");
    }
}
