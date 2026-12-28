"""Component catalog schema and provenance checks."""

import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from simulation.model.component_definition import ComponentDefinition


MANUFACTURER_ENTRY = (
    Path(__file__).resolve().parents[1] / "components" / "batteries" / "tattu-taa23003s75x6.json"
)


class ComponentDefinitionTests(unittest.TestCase):
    def setUp(self):
        directory = self.enterContext(TemporaryDirectory(prefix="component-definition-"))
        self.path = Path(directory) / "component.json"
        self.data = json.loads(MANUFACTURER_ENTRY.read_text(encoding="utf-8"))

    def load_data(self, data, *, base=None):
        self.path.write_text(json.dumps(data), encoding="utf-8")
        return ComponentDefinition.load(self.path, base=base)

    def test_tattu_entry_matches_manufacturer_specification_table(self):
        component = ComponentDefinition.load(MANUFACTURER_ENTRY)
        self.assertEqual(component.component_id, "tattu-taa23003s75x6")
        self.assertEqual((component.schema_version, component.category), (1, "battery"))
        self.assertEqual((component.manufacturer, component.sku), ("Tattu", "TAA23003S75X6"))
        self.assertEqual(component.source.kind, "manufacturer")
        self.assertEqual(
            component.source.url,
            "https://gensace.de/products/tattu-2300mah-11-1v-75c-3s1p-lipo-battery-pack-with-xt60",
        )
        self.assertIsNone(component.base_component_id)
        spec = component.specification
        self.assertEqual((spec.chemistry, spec.configuration, spec.connector), ("LiPo", "3S1P", "XT60"))
        self.assertEqual((spec.nominal_voltage_v, spec.capacity_ah, spec.advertised_discharge_c), (11.1, 2.3, 75))
        self.assertEqual(spec.approximate_mass_kg, 0.163)
        self.assertEqual(spec.approximate_dimensions_lwh_m, (0.107, 0.034, 0.022))

    def test_rejects_invalid_identity_category_version_and_provenance(self):
        for field, value, diagnostic in (
            ("component_id", "../battery", "component_id"),
            ("schema_version", 2, "schema_version"),
            ("schema_version", True, "schema_version"),
            ("category", "motor", "category"),
            ("manufacturer", "", "manufacturer"),
            ("model", None, "model"),
            ("sku", "", "sku"),
            ("source", {"kind": "manufacturer", "url": "https://"}, "source.url"),
            ("source", {"kind": "custom", "url": "https://example.org"}, "source.kind"),
        ):
            with self.subTest(field=field, value=value):
                with self.assertRaisesRegex(ValueError, diagnostic):
                    self.load_data({**self.data, field: value})

    def test_rejects_invalid_battery_properties(self):
        for field, value in (
            ("chemistry", ""),
            ("configuration", "0S1P"),
            ("nominal_voltage_v", float("nan")),
            ("capacity_ah", True),
            ("approximate_mass_kg", 0),
            ("approximate_dimensions_lwh_m", [0.1, 0.02]),
            ("approximate_dimensions_lwh_m", [0.1, 0.02, -0.03]),
            ("advertised_discharge_c", float("inf")),
            ("connector", None),
            ("internal_resistance_ohm", 0.01),
        ):
            with self.subTest(field=field, value=value):
                spec = {**self.data["specification"], field: value}
                with self.assertRaisesRegex(ValueError, field):
                    self.load_data({**self.data, "specification": spec})

    def custom_data(self, base):
        return {
            "schema_version": 1,
            "component_id": "tattu-taa23003s75x6-test-variant",
            "base_component_id": base.component_id,
            "category": "battery",
            "source": {"kind": "custom", "note": "Synthetic mass for a catalog validation test"},
            "specification": {"approximate_mass_kg": 0.17},
        }

    def test_custom_overlay_has_separate_identity_and_keeps_base_unchanged(self):
        original_bytes = MANUFACTURER_ENTRY.read_bytes()
        base = ComponentDefinition.load(MANUFACTURER_ENTRY)
        variant = self.load_data(self.custom_data(base), base=base)
        self.assertNotEqual(variant.component_id, base.component_id)
        self.assertEqual(variant.base_component_id, base.component_id)
        self.assertEqual((variant.manufacturer, variant.model, variant.sku),
                         (base.manufacturer, base.model, base.sku))
        self.assertEqual(variant.source.kind, "custom")
        self.assertIsNone(variant.source.url)
        self.assertEqual(variant.specification.approximate_mass_kg, 0.17)
        self.assertEqual(variant.specification.capacity_ah, base.specification.capacity_ah)
        self.assertEqual(base.specification.approximate_mass_kg, 0.163)
        self.assertEqual(MANUFACTURER_ENTRY.read_bytes(), original_bytes)

    def test_custom_overlay_rejects_wrong_base_duplicate_id_and_invalid_override(self):
        base = ComponentDefinition.load(MANUFACTURER_ENTRY)
        custom = self.custom_data(base)
        with self.assertRaisesRegex(ValueError, "base_component_id"):
            self.load_data(custom)
        for change, diagnostic in (
            ({"base_component_id": "wrong-battery"}, "base_component_id"),
            ({"component_id": base.component_id}, "component_id"),
            ({"specification": {"capacity_ah": -1}}, "capacity_ah"),
            ({"source": {"kind": "custom", "note": ""}}, "source.note"),
        ):
            with self.subTest(change=change):
                with self.assertRaisesRegex(ValueError, diagnostic):
                    self.load_data({**custom, **change}, base=base)

    def test_saved_variants_have_unique_ids_and_pin_manufacturer_bytes(self):
        original = MANUFACTURER_ENTRY.read_bytes()
        root = self.path.parent
        base_dir = root / "manufacturer"
        base_dir.mkdir()
        base = base_dir / MANUFACTURER_ENTRY.name
        base.write_bytes(original)
        variants = root / "variants"
        fields = {
            "base_id": "tattu-taa23003s75x6",
            "base_sha256": hashlib.sha256(original).hexdigest(),
            "display_name": "Test payload",
            "specification": {"approximate_mass_kg": 0.2, "approximate_dimensions_lwh_m": [0.11, 0.036, 0.024]},
        }
        with self.assertRaisesRegex(ValueError, "approximate_mass_kg"):
            ComponentDefinition.create_battery_variant(
                variants, base_dir, **{**fields, "specification": {"approximate_mass_kg": 0}})
        self.assertFalse(variants.exists())
        first = ComponentDefinition.create_battery_variant(variants, base_dir, **fields)
        first_bytes = first.read_bytes()
        second = ComponentDefinition.create_battery_variant(variants, base_dir, **fields)
        self.assertNotEqual(first.name, second.name)
        self.assertEqual(first.read_bytes(), first_bytes)
        self.assertEqual(base.read_bytes(), original)
        custom = ComponentDefinition.load(first, manufacturer_directory=base_dir)
        self.assertEqual(custom.display_name, "Test payload")
        self.assertEqual(custom.specification.approximate_mass_kg, 0.2)
        self.assertEqual(custom.specification.approximate_dimensions_lwh_m, (0.11, 0.036, 0.024))
        base.write_bytes(original + b" ")
        with self.assertRaisesRegex(ValueError, "pinned manufacturer definition has changed"):
            ComponentDefinition.load(first, manufacturer_directory=base_dir)

    def test_malformed_json_reports_the_definition_path(self):
        self.path.write_text("{", encoding="utf-8")
        with self.assertRaises(ValueError) as failure:
            ComponentDefinition.load(self.path)
        self.assertIn(str(self.path), str(failure.exception))
