"""Mod selection rules of the guided build, the tModLoader version gate for .tmod packages, and the variant key's compile-policy sensitivity."""
import unittest
from pathlib import Path

from scripts.tmod.tmod_file import PORT_LOADER_VERSION, loader_version_problem
from terrabuilder_pkg.installer import ModChoice


def source(kind, mod_id, *deps, problem=None):
    entry = {"id": mod_id, "kind": kind, "display_name": mod_id, "dependencies": list(deps)}
    if problem:
        entry["problem"] = problem
    return f"{kind}:{mod_id}", entry


class LoaderVersionTests(unittest.TestCase):
    def test_packages_for_this_or_older_144_releases_load(self):
        for version in ("2026.7.3.0", "2026.7.9.9", "2026.6.3.4", "2025.12.3.0", "2023.3.85.0"):
            self.assertIsNone(loader_version_problem(version), version)

    def test_packages_for_newer_releases_are_refused(self):
        # The gate compares against the pinned PORT_LOADER_VERSION, so name versions relative to it.
        port_year, port_month = PORT_LOADER_VERSION.split(".")[:2]
        self.assertIn("newer", loader_version_problem(f"{int(port_year) + 1}.1.0.0"))
        same_year_next_month = f"{port_year}.{int(port_month) + 1}.0.0"
        self.assertIn("newer", loader_version_problem(same_year_next_month))

    def test_packages_from_before_144_stable_are_refused(self):
        for version in ("2023.3.84.9", "2022.9.47.1", "0.11.8.9"):
            self.assertIn("before tModLoader 1.4.4", loader_version_problem(version), version)


class ModChoiceTests(unittest.TestCase):
    def test_choosing_a_mod_adds_its_dependencies_first(self):
        choice = ModChoice(dict([source("catalog", "Lib"), source("catalog", "Base", "Lib"),
                                 source("file", "Top", "Base")]))
        choice.toggle("file:Top", True)
        active, needed_by = choice.resolve()
        self.assertEqual(set(active), {"file:Top", "catalog:Base", "catalog:Lib"})
        self.assertEqual(needed_by["catalog:Base"], ["Top"])
        self.assertEqual(needed_by["catalog:Lib"], ["Base"])
        mods, sources = choice.build_input()
        self.assertEqual(mods, ["Lib", "Base", "Top"])
        self.assertEqual(sources["Top"]["kind"], "file")

    def test_dependency_comes_from_the_source_the_user_chose(self):
        choice = ModChoice(dict([source("catalog", "Core"), source("file", "Core"),
                                 source("catalog", "Addon", "Core")]))
        choice.toggle("file:Core", True)
        choice.toggle("catalog:Addon", True)
        self.assertEqual(choice.build_input()[1]["Core"]["kind"], "file")
        self.assertIsNotNone(choice.toggle("catalog:Core", True))
        mods, sources = choice.build_input()
        self.assertEqual(sources["Core"]["kind"], "catalog")
        self.assertEqual(mods, ["Core", "Addon"])

    def test_without_a_choice_the_open_source_build_satisfies_a_dependency(self):
        choice = ModChoice(dict([source("file", "Core"), source("catalog", "Core"),
                                 source("file", "Addon", "Core")]))
        choice.toggle("file:Addon", True)
        self.assertEqual(choice.build_input()[1]["Core"]["kind"], "catalog")

    def test_mods_whose_dependencies_cannot_be_used_are_blocked(self):
        choice = ModChoice(dict([source("file", "Orphan", "Missing"),
                                 source("file", "Broken", problem="built for a newer tModLoader"),
                                 source("file", "NeedsBroken", "Broken"),
                                 source("file", "NeedsNeedsBroken", "NeedsBroken")]))
        self.assertIn("needs Missing, which is not available", choice.blocked["file:Orphan"])
        self.assertIn("needs Broken, which can't be used", choice.blocked["file:NeedsBroken"])
        self.assertIn("needs NeedsBroken", choice.blocked["file:NeedsNeedsBroken"])


class VariantKeyTests(unittest.TestCase):
    """The compile policy (skip_aot) changes the NRO's AOT objects but not a mod's package
    bytes, so it must key the variant: build 41 re-used 39d's cached candidate because it
    didn't, and shipped a byte-identical NRO after the flags flipped."""

    @staticmethod
    def _toolchain():
        from terrabuilder_pkg.toolchain import Toolchain
        names = ("sdk", "runtime", "aot-compiler", "framework-aot", "cecil", "dotnet",
                 "mono-nx-native", "mesa", "native-deps", "tmod-runtime")
        return Toolchain(Path("/toolchain"), {"components": {n: {"digest": "d"} for n in names}})

    def test_skip_aot_flipping_rekeys_the_variant(self):
        from terrabuilder_pkg.cli import tmod_variant_key
        mods = ["FargowiltasSouls", "MagicStorage"]
        def sources(skip):
            return {m: {"kind": "git", "repo": f"repo/{m}", "commit": "c", "skip_aot": skip}
                    for m in mods}
        tc = self._toolchain()
        base = Path("/workdir/base/basekey")
        keys = {bool(skip): tmod_variant_key(base, mods, sources(skip), "profiler", tc)
                for skip in (False, True)}
        self.assertNotEqual(keys[False], keys[True])
        # and the policy is stable: same inputs, same key
        self.assertEqual(keys[False], tmod_variant_key(base, mods, sources(False), "profiler", tc))


if __name__ == "__main__":
    unittest.main()
