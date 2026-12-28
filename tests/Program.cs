using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using YggBpQuickSave.Api;
using YggBpQuickSave.Engine;
using YggBpQuickSave.Overrides;
using YggBpQuickSave.Schema;
using YggBpQuickSave.UI;
using YggBpQuickSave.Utils;

namespace YggBpQuickSave.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static void Assert(bool cond, string name)
        {
            if (cond)
            {
                _passed++;
                Console.WriteLine($"  [PASS] {name}");
            }
            else
            {
                _failed++;
                Console.Error.WriteLine($"  [FAIL] {name}");
            }
        }

        public static int Main()
        {
            Console.WriteLine("=== QuickSave v2 Unit & Contract Tests ===");

            TestSchemaRoundTripAndBase64Array();
            TestManorGridAndRotationMath();
            TestDoorWorldDirectionsAll16Cases();
            TestVanillaDefaultsRuleManifest();
            TestCorruptJsonAndHeaderValidation();
            TestSideFilePathValidation();
            TestMinimumDayEligibility();
            TestWorldStreamingSnapshotRoundTrip();
            TestInventoryIconsRoundTripAndLegacyCompat();
            TestCodecPlainEncryptedAndTamperDetection();
            TestContinueArrowLayoutExpansion();
            TestCullerRestorePolicy();
            TestExplorationUiPolicy();
            TestDoorRestorePolicy();
            TestOuterRoomPolicy();
            TestBlessingRestorePolicy();
            TestShopStockPolicy();
            TestRoomUpgradePolicy();
            TestDeepPickupAndDoorLeafRoundTrip();
            TestGarageOrientationPolicy();
            TestAnimatorDiffPolicy();
            TestPrefabResolutionPolicy();

            Console.WriteLine($"\nResult: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }

        private static void TestSchemaRoundTripAndBase64Array()
        {
            // Simulate Global Persitent Manager.DATA[16384] Base64 round-trip
            var rawInts = new int[16384];
            var rawBytes = new byte[rawInts.Length * 4];
            for (int i = 0; i < rawInts.Length; i++)
            {
                rawInts[i] = (i * 1103515245) ^ 12345;
                Buffer.BlockCopy(BitConverter.GetBytes(rawInts[i]), 0, rawBytes, i * 4, 4);
            }

            var doc = new QuickSaveDocument
            {
                FormatVersion = QuickSaveDocument.CurrentFormatVersion,
                Header = new SaveHeader
                {
                    ProfileSlot = 2,
                    CurrentDay = 42,
                    SavedUtc = "2026-11-29T15:00:00Z",
                    GameVersion = "1.6.1",
                    RequiredRoomMods = new List<string> { "ExampleRoomMod" },
                    ActiveMods = new Dictionary<string, string>
                    {
                        ["YggBp-QuickSave"] = "0.9.0",
                        ["ExampleRoomMod"] = "0.1.0"
                    }
                },
                Layout = new LayoutSnapshot
                {
                    OuterRoom = new SavedRoomSnapshot
                    {
                        Key = "OUTER",
                        Name = "Shrine",
                        EngineName = "SHRINE",
                        PrefabName = "Shrine",
                        IsOuterRoom = true,
                        Rotation = Rotation.Rotate180,
                        DraftOrderIndex = 2
                    },
                    Rooms = new List<SavedRoomSnapshot>
                    {
                        new SavedRoomSnapshot
                        {
                            Key = "C2#0",
                            Name = "Parlor",
                            EngineName = "PARLOR",
                            PrefabName = "Parlor",
                            UpgradeLevelAtDraft = 0, // Drafted pre-upgrade!
                            Column = Column.C,
                            Rank = Rank.R2,
                            Rotation = Rotation.Rotate90,
                            DraftOrderIndex = 0
                        },
                        new SavedRoomSnapshot
                        {
                            Key = "D2#0",
                            Name = "Example Custom Room",
                            EngineName = "EXAMPLE CUSTOM ROOM",
                            PrefabName = "MOD EXAMPLE CUSTOM ROOM",
                            UpgradeLevelAtDraft = 1,
                            Column = Column.D,
                            Rank = Rank.R2,
                            Rotation = Rotation.Rotate270,
                            DraftOrderIndex = 1,
                            OwnerModId = "ExampleRoomMod",
                            ModRoomStateJson = "{\"alreadyEntered\":true}"
                        }
                    }
                },
                Inventory = new InventorySnapshot
                {
                    Steps = 37,
                    Keys = 4,
                    Gems = 6,
                    Gold = 128,
                    Dice = 2,
                    Stars = 19,
                    PickedUpItems = new List<string> { "SHOVEL", "METAL DETECTOR", "KEYCARD" }
                },
                SystemFsms = new Dictionary<string, FsmObjectSnapshot>
                {
                    ["/Global Persitent Manager"] = new FsmObjectSnapshot
                    {
                        Path = "/Global Persitent Manager",
                        Fsms = new List<FsmComponentSnapshot>
                        {
                            new FsmComponentSnapshot
                            {
                                FsmName = "FSM",
                                ActiveState = "Load complete 2",
                                Variables = new Dictionary<string, FsmVarDto>
                                {
                                    ["Apple Orchard Open"] = new FsmVarDto { T = "bool", B = true },
                                    ["Upgrade Parlor"] = new FsmVarDto { T = "int", I = 3 },
                                    ["Reservoir Level"] = new FsmVarDto { T = "int", I = 6 },
                                    ["DATA"] = new FsmVarDto { T = "intArrayB64", ElemType = "Int", B64 = Convert.ToBase64String(rawBytes) }
                                }
                            }
                        }
                    }
                },
                SideFiles = new Dictionary<string, SideFileSnapshot>
                {
                    ["UserData/ExampleRoomMod/saves/slot2/upgrades.txt"] = new SideFileSnapshot
                    {
                        OwnerModId = "ExampleRoomMod",
                        RelativePath = "UserData/ExampleRoomMod/saves/slot2/upgrades.txt",
                        Existed = true,
                        ContentBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("EXAMPLE CUSTOM ROOM=1\n"))
                    }
                }
            };

            string json = JsonSerializer.Serialize(doc, QuickSaveJson.Options);
            Assert(json.Length < 120_000, $"Compact JSON size with 16384-int DATA ({json.Length / 1024} KB < 120 KB)");

            var parsed = JsonSerializer.Deserialize<QuickSaveDocument>(json, QuickSaveJson.Options);
            Assert(parsed != null && parsed.FormatVersion == QuickSaveDocument.CurrentFormatVersion, "FormatVersion preserved");
            Assert(parsed.Header.ProfileSlot == 2 && parsed.Header.CurrentDay == 42, "Header slot/day preserved");
            Assert(parsed.Header.RequiredRoomMods.Count == 1 && parsed.Header.RequiredRoomMods[0] == "ExampleRoomMod", "RequiredRoomMods preserved");
            Assert(parsed.Layout.OuterRoom?.EngineName == "SHRINE", "OuterRoom preserved");
            Assert(parsed.Layout.Rooms.Count == 2 && parsed.Layout.Rooms[0].UpgradeLevelAtDraft == 0, "Pre-upgrade room variant preserved");
            Assert(parsed.Layout.Rooms[1].OwnerModId == "ExampleRoomMod", "Custom room OwnerModId preserved");

            // Decode Base64 DATA array and verify exact bit parity across all 16,384 ints
            var b64 = parsed.SystemFsms["/Global Persitent Manager"].Fsms[0].Variables["DATA"].B64;
            byte[] decodedBytes = Convert.FromBase64String(b64);
            bool allMatch = decodedBytes.Length == rawBytes.Length;
            for (int i = 0; i < rawInts.Length && allMatch; i++)
            {
                if (BitConverter.ToInt32(decodedBytes, i * 4) != rawInts[i]) allMatch = false;
            }
            Assert(allMatch, "16,384-int DATA Base64 bit-exact round-trip");

            string decodedUpgradeFile = System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(parsed.SideFiles["UserData/ExampleRoomMod/saves/slot2/upgrades.txt"].ContentBase64));
            Assert(decodedUpgradeFile == "EXAMPLE CUSTOM ROOM=1\n", "SideFileSnapshot UTF-8/Base64 round-trip");
        }

        private static void TestManorGridAndRotationMath()
        {
            var a1 = new ManorPosition(Rank.R1, Column.A);
            var c1 = new ManorPosition(Rank.R1, Column.C);
            var e9 = new ManorPosition(Rank.R9, Column.E);

            Assert(a1.IsValid && a1.TileIndex == 1 && a1.ToString() == "A1", "A1 tile index = 1");
            Assert(c1.IsValid && c1.TileIndex == 3 && c1.ToString() == "C1", "C1 (Entrance Hall) tile index = 3");
            Assert(e9.IsValid && e9.TileIndex == 45 && e9.ToString() == "E9", "E9 tile index = 45");
            Assert(ManorExtensions.ToColumn(-1) == Column.Unspecified && ManorExtensions.ToColumn(5) == Column.Unspecified, "Out-of-bounds Column -> Unspecified");
            Assert(ManorExtensions.ToRank(-1) == Rank.Unspecified && ManorExtensions.ToRank(9) == Rank.Unspecified, "Out-of-bounds Rank -> Unspecified");

            Assert(ManorExtensions.ToRotation(0f) == Rotation.Rotate0, "0 deg -> Rotate0");
            Assert(ManorExtensions.ToRotation(90f) == Rotation.Rotate90, "90 deg -> Rotate90");
            Assert(ManorExtensions.ToRotation(180f) == Rotation.Rotate180, "180 deg -> Rotate180");
            Assert(ManorExtensions.ToRotation(270f) == Rotation.Rotate270, "270 deg -> Rotate270");
            Assert(ManorExtensions.ToRotation(-90f) == Rotation.Rotate270, "-90 deg -> Rotate270");
            Assert(ManorExtensions.ToRotation(450f) == Rotation.Rotate90, "450 deg -> Rotate90");
        }

        private static void TestDoorWorldDirectionsAll16Cases()
        {
            string[] doorNames = { "N Door", "E Door", "S Door", "W Door" };
            bool allOk = true;
            for (int baseDir = 0; baseDir < 4; baseDir++)
            {
                for (int rotSteps = 0; rotSteps < 4; rotSteps++)
                {
                    int expected = (baseDir + rotSteps) % 4;
                    int? actual = RoomHelper.GetDoorWorldDir(doorNames[baseDir], rotSteps * 90f);
                    if (!actual.HasValue || actual.Value != expected) allOk = false;
                }
            }
            Assert(allOk, "All 16 door-name x rotation world-direction mappings");

            Assert(RoomHelper.DirectionToDelta(0) == (0, 1), "North delta = (0, +1)");
            Assert(RoomHelper.DirectionToDelta(1) == (1, 0), "East delta = (+1, 0)");
            Assert(RoomHelper.DirectionToDelta(2) == (0, -1), "South delta = (0, -1)");
            Assert(RoomHelper.DirectionToDelta(3) == (-1, 0), "West delta = (-1, 0)");
        }

        private static void TestVanillaDefaultsRuleManifest()
        {
            string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "rules", "vanilla_defaults.json"));
            Assert(File.Exists(path), $"vanilla_defaults.json exists at {path}");
            string json = File.ReadAllText(path);
            var manifest = JsonSerializer.Deserialize<QuickSaveRuleManifest>(json, QuickSaveJson.Options);
            Assert(manifest != null && manifest.Id == "QuickSave.VanillaDefaults", "Manifest Id parsed");
            Assert(manifest.GlobalIgnorePaths.Count >= 5, "GlobalIgnorePaths parsed");
            Assert(manifest.Rooms.ContainsKey("PARLOR") && manifest.Rooms.ContainsKey("PUMP ROOM") && manifest.Rooms.ContainsKey("BOILER ROOM"), "Vanilla room rules parsed");
            Assert(manifest.Rooms["PUMP ROOM"].PostLoadEvents.Count == 1 && manifest.Rooms["PUMP ROOM"].PostLoadEvents[0].Event == "Update", "PostLoadEvents parsed");
        }

        private static void TestCorruptJsonAndHeaderValidation()
        {
            bool threw = false;
            try
            {
                JsonSerializer.Deserialize<QuickSaveDocument>("{ broken json :::", QuickSaveJson.Options);
            }
            catch (JsonException)
            {
                threw = true;
            }
            Assert(threw, "Corrupt JSON throws JsonException cleanly for quarantine path");
        }

        private static void TestSideFilePathValidation()
        {
            string gameRoot = Path.Combine(Path.GetTempPath(), "QuickSavePathTest");
            string userData = Path.Combine(gameRoot, "UserData");

            Assert(SideFileSnapshotter.TryResolveSafePath(gameRoot, userData, "UserData/ExampleMod/slot1/state.json", out _),
                "SideFileSnapshotter allows relative UserData file");
            Assert(!SideFileSnapshotter.TryResolveSafePath(gameRoot, userData, "C:\\Windows\\win.ini", out _),
                "SideFileSnapshotter rejects rooted Windows path");
            Assert(!SideFileSnapshotter.TryResolveSafePath(gameRoot, userData, "/etc/passwd", out _),
                "SideFileSnapshotter rejects rooted POSIX path");
            Assert(!SideFileSnapshotter.TryResolveSafePath(gameRoot, userData, "UserData/../Mods/Evil.dll", out _),
                "SideFileSnapshotter rejects traversal out of UserData");
            Assert(!SideFileSnapshotter.TryResolveSafePath(gameRoot, userData, "UserDataEvil/file.txt", out _),
                "SideFileSnapshotter rejects sibling prefix directory");
            Assert(!SideFileSnapshotter.TryResolveSafePath(gameRoot, userData, "UserData/ExampleMod/payload.dll", out _),
                "SideFileSnapshotter rejects .dll extension inside UserData");
        }

        private static void TestMinimumDayEligibility()
        {
            Assert(SafetyGuard.MinimumQuickSaveDay == 2, "MinimumQuickSaveDay is Day 2");
            Assert(!SafetyGuard.IsDayEligible(-1), "Negative day is ineligible");
            Assert(!SafetyGuard.IsDayEligible(0), "Day 0 (empty slot) is ineligible");
            Assert(!SafetyGuard.IsDayEligible(1), "Day 1 is ineligible");
            Assert(SafetyGuard.IsDayEligible(2), "Day 2 is eligible");
            Assert(SafetyGuard.IsDayEligible(45), "Day 45 is eligible");
        }

        private static void TestWorldStreamingSnapshotRoundTrip()
        {
            var doc = new QuickSaveDocument
            {
                FormatVersion = QuickSaveDocument.CurrentFormatVersion,
                Header = new SaveHeader { ProfileSlot = 1, CurrentDay = 5 },
                WorldStreaming = new WorldStreamingSnapshot
                {
                    GridState = 0,
                    IsPlayerOutside = true,
                    LoadedEnvironmentParts = new List<string>
                    {
                        "/TERRAIN/EAST SECTOR/_APPLE ORCHARD",
                        "/UNDERGROUND/Candle Room/_CULLABLE - candle room"
                    },
                    ActiveAddressablesTriggers = new List<int> { 16, 7 },
                    WorldCullers = new List<CullerStateSnapshot>
                    {
                        new CullerStateSnapshot { Path = "/TERRAIN/EAST SECTOR", ComponentIndex = 0, CullingType = 0, IsDrawing = true, Enabled = true },
                        new CullerStateSnapshot { Path = "/UNDERGROUND/Reservoir", ComponentIndex = 1, CullingType = 1, IsDrawing = false, Enabled = true }
                    },
                    VisibilityDiffsByRoot = new Dictionary<string, Dictionary<string, bool>>
                    {
                        ["/TERRAIN"] = new Dictionary<string, bool>
                        {
                            ["EAST SECTOR/_APPLE ORCHARD/Back Orchard (cull)"] = true,
                            ["DRIVE SECTOR/ALWAYS ON/ONLY FROM HOUSE"] = false
                        }
                    },
                    WorldTransformDiffs = new List<WorldTransformDiff>
                    {
                        new WorldTransformDiff
                        {
                            Path = "/UNDERGROUND/Candle Room",
                            LocalPosition = new Vec3Dto { X = -16f, Y = -9f, Z = 10f }
                        }
                    },
                    SplineControllers = new List<SplineControllerSnapshot>
                    {
                        new SplineControllerSnapshot
                        {
                            Path = "/UNDERGROUND/Basement/_CULLABLE - basement/_GAMEPLAY/Pullers and Lifters/PULLER A - FIRST/PULLER OBJECT",
                            Position = 0.725f,
                            Direction = 1,
                            Enabled = true
                        }
                    }
                }
            };

            string json = JsonSerializer.Serialize(doc, QuickSaveJson.Options);
            var parsed = JsonSerializer.Deserialize<QuickSaveDocument>(json, QuickSaveJson.Options);

            Assert(parsed?.WorldStreaming != null, "WorldStreamingSnapshot deserialized");
            Assert(parsed.WorldStreaming.IsPlayerOutside, "IsPlayerOutside preserved");
            Assert(parsed.WorldStreaming.LoadedEnvironmentParts.Count == 2 &&
                   parsed.WorldStreaming.LoadedEnvironmentParts[0] == "/TERRAIN/EAST SECTOR/_APPLE ORCHARD",
                "LoadedEnvironmentParts preserved");
            Assert(parsed.WorldStreaming.ActiveAddressablesTriggers.Count == 2 &&
                   parsed.WorldStreaming.ActiveAddressablesTriggers[0] == 16,
                "ActiveAddressablesTriggers preserved");
            Assert(parsed.WorldStreaming.WorldCullers.Count == 2 &&
                   parsed.WorldStreaming.WorldCullers[0].IsDrawing &&
                   parsed.WorldStreaming.WorldCullers[1].ComponentIndex == 1 &&
                   !parsed.WorldStreaming.WorldCullers[1].IsDrawing,
                "WorldCullers multi-component index and state preserved");
            Assert(parsed.WorldStreaming.VisibilityDiffsByRoot.TryGetValue("/TERRAIN", out var diffs) &&
                   diffs["EAST SECTOR/_APPLE ORCHARD/Back Orchard (cull)"] &&
                   !diffs["DRIVE SECTOR/ALWAYS ON/ONLY FROM HOUSE"],
                "VisibilityDiffsByRoot preserved");
            Assert(parsed.WorldStreaming.WorldTransformDiffs.Count == 1 &&
                   parsed.WorldStreaming.WorldTransformDiffs[0].Path == "/UNDERGROUND/Candle Room" &&
                   Math.Abs(parsed.WorldStreaming.WorldTransformDiffs[0].LocalPosition.X - (-16f)) < 1e-4f,
                "WorldTransformDiffs preserved");
            Assert(parsed.WorldStreaming.SplineControllers.Count == 1 &&
                   Math.Abs(parsed.WorldStreaming.SplineControllers[0].Position - 0.725f) < 1e-4f &&
                   parsed.WorldStreaming.SplineControllers[0].Direction == 1,
                "SplineControllers preserved");
        }

        private static void TestInventoryIconsRoundTripAndLegacyCompat()
        {
            // New save format: InventoryIcons captured explicitly alongside PickedUpItems
            var doc = new QuickSaveDocument
            {
                FormatVersion = QuickSaveDocument.CurrentFormatVersion,
                Header = new SaveHeader { ProfileSlot = 1, CurrentDay = 7 },
                Inventory = new InventorySnapshot
                {
                    PickedUpItems = new List<string> { "SLEDGE HAMMER", "EMERALD BRACELET" },
                    InventoryIcons = new List<string> { "Sledge Hammer Icon", "Emerald Bracelet Icon" }
                }
            };

            string json = JsonSerializer.Serialize(doc, QuickSaveJson.Options);
            var parsed = JsonSerializer.Deserialize<QuickSaveDocument>(json, QuickSaveJson.Options);
            Assert(parsed?.Inventory?.InventoryIcons != null &&
                   parsed.Inventory.InventoryIcons.Count == 2 &&
                   parsed.Inventory.InventoryIcons[0] == "Sledge Hammer Icon" &&
                   parsed.Inventory.InventoryIcons[1] == "Emerald Bracelet Icon",
                "InventoryIcons round-trips exact Blueprint icon names");

            // Legacy save format (no inventoryIcons property): deserializes as null so Restore derives icons from PickedUpItems
            string legacyJson = "{\"formatVersion\":2,\"header\":{\"profileSlot\":1,\"currentDay\":7},\"inventory\":{\"pickedUpItems\":[\"SLEDGE HAMMER\",\"EMERALD BRACELET\"]}}";
            var legacy = JsonSerializer.Deserialize<QuickSaveDocument>(legacyJson, QuickSaveJson.Options);
            Assert(legacy?.Inventory != null &&
                   legacy.Inventory.InventoryIcons == null &&
                   legacy.Inventory.PickedUpItems.Count == 2 &&
                   legacy.Inventory.PickedUpItems[1] == "EMERALD BRACELET",
                "Legacy QuickSave JSON without inventoryIcons deserializes InventoryIcons as null for fallback derivation");
        }

        private static bool ContainsAscii(byte[] haystack, string needle)
        {
            byte[] pat = System.Text.Encoding.UTF8.GetBytes(needle);
            if (pat.Length == 0 || pat.Length > haystack.Length) return false;
            for (int i = 0; i <= haystack.Length - pat.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < pat.Length; j++)
                {
                    if (haystack[i + j] != pat[j]) { match = false; break; }
                }
                if (match) return true;
            }
            return false;
        }

        private static void TestCodecPlainEncryptedAndTamperDetection()
        {
            var doc = new QuickSaveDocument
            {
                FormatVersion = QuickSaveDocument.CurrentFormatVersion,
                Header = new SaveHeader
                {
                    ProfileSlot = 3,
                    CurrentDay = 19,
                    SavedUtc = "2026-12-03T15:00:00Z",
                    GameVersion = "1.6.1"
                },
                Layout = new LayoutSnapshot
                {
                    Rooms = new List<SavedRoomSnapshot>
                    {
                        new SavedRoomSnapshot
                        {
                            Key = "C9#0",
                            Name = "Room 46",
                            EngineName = "ROOM 46",
                            PrefabName = "Room 46",
                            Column = Column.C,
                            Rank = Rank.R9,
                            Rotation = Rotation.Rotate0
                        }
                    }
                },
                Inventory = new InventorySnapshot
                {
                    Steps = 44,
                    Keys = 3,
                    Gems = 8,
                    Gold = 210,
                    PickedUpItems = new List<string> { "SANCTUM KEY", "BASEMENT KEY", "SILVER KEY" }
                }
            };

            // 1. Build-configuration default matches Debug (plain) vs Release (encrypted)
#if DEBUG
            Assert(!QuickSaveCodec.UseEncryptedFormatByDefault, "Debug build defaults to human-readable JSON");
            byte[] defaultBytes = QuickSaveCodec.Serialize(doc);
            Assert(!QuickSaveCodec.IsEncrypted(defaultBytes), "Debug default Serialize outputs plain JSON");
#else
            Assert(QuickSaveCodec.UseEncryptedFormatByDefault, "Release build defaults to obfuscated/encrypted format");
            byte[] defaultBytes = QuickSaveCodec.Serialize(doc);
            Assert(QuickSaveCodec.IsEncrypted(defaultBytes), "Release default Serialize outputs BPQS envelope");
#endif

            // 2. Plain JSON mode: human-readable & round-trips cleanly
            byte[] plainBytes = QuickSaveCodec.Serialize(doc, encrypt: false);
            string plainText = System.Text.Encoding.UTF8.GetString(plainBytes);
            Assert(!QuickSaveCodec.IsEncrypted(plainBytes) &&
                   plainText.TrimStart().StartsWith("{") &&
                   plainText.Contains("\n") &&
                   plainText.Contains("ROOM 46"),
                "Plain mode produces indented human-readable JSON");

            var fromPlain = QuickSaveCodec.Deserialize(plainBytes, out bool plainWasEnc);
            Assert(!plainWasEnc &&
                   fromPlain?.Header?.CurrentDay == 19 &&
                   fromPlain.Layout.Rooms.Count == 1 &&
                   fromPlain.Layout.Rooms[0].EngineName == "ROOM 46" &&
                   fromPlain.Inventory.PickedUpItems.Count == 3,
                "Plain JSON deserializes cleanly via QuickSaveCodec");

            // 3. Encrypted mode: opaque, randomized IV, no plaintext leaks, round-trips cleanly
            byte[] encBytes1 = QuickSaveCodec.Serialize(doc, encrypt: true);
            byte[] encBytes2 = QuickSaveCodec.Serialize(doc, encrypt: true);
            Assert(QuickSaveCodec.IsEncrypted(encBytes1), "Encrypted output starts with BPQS magic header");
            Assert(!ContainsAscii(encBytes1, "ROOM 46") &&
                   !ContainsAscii(encBytes1, "SANCTUM KEY") &&
                   !ContainsAscii(encBytes1, "formatVersion") &&
                   !ContainsAscii(encBytes1, "header"),
                "Encrypted output leaks no spoiler strings or JSON field names");
            Assert(encBytes1.Length == encBytes2.Length && !encBytes1.AsSpan().SequenceEqual(encBytes2),
                "Encrypted output uses random IV (non-deterministic ciphertext)");
            Assert(encBytes1.Length < plainBytes.Length,
                $"Encrypted+compressed output ({encBytes1.Length} B) is smaller than indented JSON ({plainBytes.Length} B)");

            var fromEnc = QuickSaveCodec.Deserialize(encBytes1, out bool encWasEnc);
            Assert(encWasEnc &&
                   fromEnc?.Header?.ProfileSlot == 3 &&
                   fromEnc.Header.CurrentDay == 19 &&
                   fromEnc.Layout.Rooms.Count == 1 &&
                   fromEnc.Layout.Rooms[0].EngineName == "ROOM 46" &&
                   fromEnc.Inventory.Gold == 210 &&
                   fromEnc.Inventory.PickedUpItems[0] == "SANCTUM KEY",
                "Encrypted BPQS envelope deserializes bit-for-bit via QuickSaveCodec");

            // 4. File I/O cross-format & UTF-8 BOM compatibility
            string tempDir = Path.Combine(Path.GetTempPath(), "QuickSaveCodecTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                string slotPath = Path.Combine(tempDir, "slot3.json");

                QuickSaveCodec.WriteFileAtomic(slotPath, doc, encrypt: false);
                var readPlain = QuickSaveCodec.ReadFile(slotPath, out _, out bool fileWasEnc1);
                Assert(!fileWasEnc1 && readPlain?.Header?.CurrentDay == 19 && !File.Exists(slotPath + ".tmp"),
                    "WriteFileAtomic(plain) -> ReadFile succeeds without leftover .tmp");

                QuickSaveCodec.WriteFileAtomic(slotPath, doc, encrypt: true);
                var readEnc = QuickSaveCodec.ReadFile(slotPath, out _, out bool fileWasEnc2);
                Assert(fileWasEnc2 && readEnc?.Header?.CurrentDay == 19 && !File.Exists(slotPath + ".tmp"),
                    "WriteFileAtomic(encrypted) overwrites slot cleanly and ReadFile auto-detects");

                // Plain JSON with UTF-8 BOM (e.g., hand-edited in Notepad)
                byte[] bomBytes = new byte[3 + plainBytes.Length];
                bomBytes[0] = 0xEF; bomBytes[1] = 0xBB; bomBytes[2] = 0xBF;
                Buffer.BlockCopy(plainBytes, 0, bomBytes, 3, plainBytes.Length);
                File.WriteAllBytes(slotPath, bomBytes);
                var readBom = QuickSaveCodec.ReadFile(slotPath, out _, out bool bomWasEnc);
                Assert(!bomWasEnc && readBom?.Header?.CurrentDay == 19,
                    "ReadFile handles plain JSON with UTF-8 BOM");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }

            // 5. Tamper, truncation, version mismatch, and empty-file rejection
            static bool ExpectThrows<TEx>(Action action) where TEx : Exception
            {
                try { action(); return false; }
                catch (TEx) { return true; }
            }

            byte[] tamperedCipher = (byte[])encBytes1.Clone();
            tamperedCipher[25] ^= 0x01;
            Assert(ExpectThrows<InvalidDataException>(() => QuickSaveCodec.Deserialize(tamperedCipher)),
                "Flipped ciphertext bit fails HMAC integrity check");

            byte[] tamperedIv = (byte[])encBytes1.Clone();
            tamperedIv[6] ^= 0x80;
            Assert(ExpectThrows<InvalidDataException>(() => QuickSaveCodec.Deserialize(tamperedIv)),
                "Flipped IV bit fails HMAC integrity check");

            byte[] tamperedMac = (byte[])encBytes1.Clone();
            tamperedMac[tamperedMac.Length - 1] ^= 0x01;
            Assert(ExpectThrows<InvalidDataException>(() => QuickSaveCodec.Deserialize(tamperedMac)),
                "Flipped HMAC bit fails integrity check");

            byte[] truncated = new byte[40];
            Buffer.BlockCopy(encBytes1, 0, truncated, 0, truncated.Length);
            Assert(ExpectThrows<InvalidDataException>(() => QuickSaveCodec.Deserialize(truncated)),
                "Truncated BPQS envelope rejected cleanly");

            byte[] badVersion = (byte[])encBytes1.Clone();
            badVersion[4] = 99;
            Assert(ExpectThrows<InvalidDataException>(() => QuickSaveCodec.Deserialize(badVersion)),
                "Unsupported BPQS envelope version rejected cleanly");

            Assert(ExpectThrows<InvalidDataException>(() => QuickSaveCodec.Deserialize(Array.Empty<byte>())),
                "Empty file rejected cleanly");

            Assert(ExpectThrows<JsonException>(() => QuickSaveCodec.Deserialize(System.Text.Encoding.UTF8.GetBytes("{ broken json :::"))),
                "Corrupt plain JSON rejected with JsonException");
        }

        private static void TestContinueArrowLayoutExpansion()
        {
            Console.WriteLine("\n[TestContinueArrowLayoutExpansion]");

            // Vanilla CONTINUE @2.5 (~1.196) -> CONTINUE (QUICKSAVE) @2.5 (~2.976), scaled up to hover fontSize 2.8
            float idleDelta = ContinueArrowLayout.ComputeHalfWidthExpansion(
                vanillaWidth: 1.1959f,
                targetWidth: 2.9756f,
                currentFontSize: 2.5f,
                tmpScaleX: 1.0001f,
                arrowSelectorScaleX: 1.0f);
            float expectedHoverDelta = (2.9756f - 1.1959f) * 0.5f * (2.8f / 2.5f) * 1.0001f;
            Assert(Math.Abs(idleDelta - expectedHoverDelta) < 0.0005f,
                $"Idle fontSize=2.5 expands to hover width delta ({idleDelta:F4} ~= {expectedHoverDelta:F4})");

            // Already hovered (fontSize=2.8): no extra hover scale applied
            float hoverDelta = ContinueArrowLayout.ComputeHalfWidthExpansion(
                vanillaWidth: 1.3394f,
                targetWidth: 3.3327f,
                currentFontSize: 2.8f,
                tmpScaleX: 1.0f,
                arrowSelectorScaleX: 1.0f);
            Assert(Math.Abs(hoverDelta - ((3.3327f - 1.3394f) * 0.5f)) < 0.0005f,
                $"Hover fontSize=2.8 uses exact half-width delta without double-scaling ({hoverDelta:F4})");

            // Same or shorter text -> zero expansion
            Assert(ContinueArrowLayout.ComputeHalfWidthExpansion(1.34f, 1.34f, 2.5f) == 0f,
                "Equal width text produces 0 arrow expansion");
            Assert(ContinueArrowLayout.ComputeHalfWidthExpansion(1.34f, 1.00f, 2.5f) == 0f,
                "Shorter text produces 0 arrow expansion");

            // Invalid / uninitialized measurements -> safe fallback
            Assert(ContinueArrowLayout.ComputeHalfWidthExpansion(0f, 3.0f, 2.5f) == ContinueArrowLayout.FallbackQuicksaveHalfExpand,
                "Zero vanilla width falls back to default expansion");
            Assert(ContinueArrowLayout.ComputeHalfWidthExpansion(float.NaN, 3.0f, 2.5f) == ContinueArrowLayout.FallbackQuicksaveHalfExpand,
                "NaN measurement falls back to default expansion");
        }

        private static void TestCullerRestorePolicy()
        {
            Console.WriteLine("\n[TestCullerRestorePolicy]");

            // Plain base Culler in Auto with _last_enabled=false (e.g. /ROOMS, _NORTH RIVER, GROUND PANELS)
            // MUST remain passive so child rooms like /ROOMS/Entrance Hall are never disabled.
            Assert(
                CullerRestorePolicy.Decide(CullerRestorePolicy.CullingAuto, savedIsDrawing: false, isDynamicCuller: false)
                    == CullerRestoreAction.LeavePassiveAuto,
                "Plain base Culler in Auto with savedIsDrawing=false stays passive (fixes Entrance Hall glitch)");

            Assert(
                CullerRestorePolicy.Decide(CullerRestorePolicy.CullingAuto, savedIsDrawing: true, isDynamicCuller: false)
                    == CullerRestoreAction.ForceTurnOn,
                "Plain base Culler in Auto with savedIsDrawing=true forces TurnOn");

            // Forced_off & Forced_on always apply regardless of dynamic vs base Culler (preserves Reservoir fix)
            Assert(
                CullerRestorePolicy.Decide(CullerRestorePolicy.CullingForcedOff, savedIsDrawing: false, isDynamicCuller: false)
                    == CullerRestoreAction.ForceTurnOff,
                "Plain base Culler in Forced_off forces TurnOff (Reservoir/underground cull)");

            Assert(
                CullerRestorePolicy.Decide(CullerRestorePolicy.CullingForcedOff, savedIsDrawing: true, isDynamicCuller: true)
                    == CullerRestoreAction.ForceTurnOff,
                "Dynamic Culler in Forced_off forces TurnOff");

            Assert(
                CullerRestorePolicy.Decide(CullerRestorePolicy.CullingForcedOn, savedIsDrawing: false, isDynamicCuller: false)
                    == CullerRestoreAction.ForceTurnOn,
                "Plain base Culler in Forced_on forces TurnOn");

            // Dynamic Cullers (Room / ExternalObjects) in Auto follow saved _last_enabled
            Assert(
                CullerRestorePolicy.Decide(CullerRestorePolicy.CullingAuto, savedIsDrawing: true, isDynamicCuller: true)
                    == CullerRestoreAction.ForceTurnOn,
                "Dynamic Culler (Room/ExternalObjects) in Auto with savedIsDrawing=true forces TurnOn");

            Assert(
                CullerRestorePolicy.Decide(CullerRestorePolicy.CullingAuto, savedIsDrawing: false, isDynamicCuller: true)
                    == CullerRestoreAction.ForceTurnOff,
                "Dynamic Culler (Room/ExternalObjects) in Auto with savedIsDrawing=false forces TurnOff");
        }

        private static void TestExplorationUiPolicy()
        {
            Console.WriteLine("\n[TestExplorationUiPolicy]");

            Assert(ExplorationUiPolicy.IsMenuIdleState("start"), "start is a valid Tab menu idle state");
            Assert(ExplorationUiPolicy.IsMenuIdleState("start 2"), "start 2 is a valid Tab menu idle state");
            Assert(!ExplorationUiPolicy.IsMenuIdleState("State 11"), "State 11 (deactivated) is not idle");
            Assert(!ExplorationUiPolicy.IsMenuIdleState("DRAFTING MAP"), "DRAFTING MAP is not idle");

            Assert(ExplorationUiPolicy.IsMenuOpenState("Menu State"), "Menu State is recognized as legitimately open");
            Assert(ExplorationUiPolicy.IsMenuBlockedState("State 11"), "State 11 is classified as blocked");
            Assert(ExplorationUiPolicy.IsMenuBlockedState("DRAFTING MAP"), "DRAFTING MAP is classified as blocked");
            Assert(!ExplorationUiPolicy.IsMenuBlockedState("Menu State"), "Menu State is NOT classified as blocked");

            Assert(
                !ExplorationUiPolicy.ShouldHealMenuAfterLoad(true, true, "start", false, false, false),
                "Healthy MENU in 'start' needs no post-load repair");
            Assert(
                ExplorationUiPolicy.ShouldHealMenuAfterLoad(true, true, "State 11", false, false, false),
                "Deactivated MENU in 'State 11' triggers post-load repair");
            Assert(
                ExplorationUiPolicy.ShouldHealMenuAfterLoad(true, true, "start", false, false, true),
                "Stale currently frozen=true on MENU triggers post-load repair");

            // Watchdog safety: never disturb legitimate player modals
            Assert(
                !ExplorationUiPolicy.ShouldWatchdogHealMenu(anyLegitimateModalOpen: true, true, true, "State 11"),
                "Watchdog stands down whenever a legitimate modal/draft/pause is open");
            Assert(
                ExplorationUiPolicy.ShouldWatchdogHealMenu(anyLegitimateModalOpen: false, true, true, "State 11"),
                "Watchdog recovers orphaned State 11 lockout when no modal is open");
            Assert(
                ExplorationUiPolicy.ShouldWatchdogHealMenu(anyLegitimateModalOpen: false, true, true, "DRAFTING MAP"),
                "Watchdog recovers orphaned DRAFTING MAP lockout when no draft is active");
            Assert(
                !ExplorationUiPolicy.ShouldWatchdogHealMenu(anyLegitimateModalOpen: false, true, true, "Menu State"),
                "Watchdog never closes a legitimately open Menu State");
        }

        private static void TestDoorRestorePolicy()
        {
            Console.WriteLine("\n[TestDoorRestorePolicy]");

            // Security door detection from bool or state (covers existing v0.9 saves too)
            var secByBool = new DoorSnapshot { Name = "W Door", ActiveSelf = true, Locked = true, Security = true, ActiveState = "Wait Security" };
            var secByState = new DoorSnapshot { Name = "E Door", ActiveSelf = true, Locked = true, Security = false, ActiveState = "Wait Security" };
            var secMidInit = new DoorSnapshot { Name = "N Door", ActiveSelf = true, Locked = true, Security = false, ActiveState = "Security Switch" };
            var regLocked = new DoorSnapshot { Name = "N Door", ActiveSelf = true, Locked = true, Security = false, ActiveState = "Wait 2" };
            var regInit = new DoorSnapshot { Name = "S Door", ActiveSelf = true, Locked = false, Security = false, ActiveState = "State 2" };
            var openedSec = new DoorSnapshot { Name = "W Door", ActiveSelf = true, Locked = true, Security = true, ActiveState = "State 7" };

            Assert(DoorRestorePolicy.IsSecurityDoor(secByBool), "Security=true + Wait Security detected as Security Door");
            Assert(DoorRestorePolicy.IsSecurityDoor(secByState), "Wait Security state detected as Security Door even if Security bool false");
            Assert(DoorRestorePolicy.IsSecurityDoor(secMidInit), "Security Switch state detected as Security Door");
            Assert(!DoorRestorePolicy.IsSecurityDoor(regLocked), "Regular locked door in Wait 2 is NOT Security Door");
            Assert(!DoorRestorePolicy.IsSecurityDoor(null), "Null DoorSnapshot is NOT Security Door");

            // Target resting state resolution
            Assert(DoorRestorePolicy.ResolveTargetState(secByBool, isSecurity: true) == "Wait Security", "Locked Security Door stays in Wait Security");
            Assert(DoorRestorePolicy.ResolveTargetState(secMidInit, isSecurity: true) == "Wait Security", "Transient Security Switch resolves to Wait Security");
            Assert(DoorRestorePolicy.ResolveTargetState(openedSec, isSecurity: true) == "State 7", "Opened Security Door preserves State 7");
            Assert(DoorRestorePolicy.ResolveTargetState(regLocked, isSecurity: false) == "Wait 2", "Regular locked door stays in Wait 2");
            Assert(DoorRestorePolicy.ResolveTargetState(regInit, isSecurity: false) == "Wait 2", "Transient State 2 resolves to Wait 2");

            // Door Code child visual visibility (mirrors vanilla State 38 Security Switch)
            Assert(DoorRestorePolicy.ShouldActivateDoorCodeChild("Security Door", isSecurity: true, hasSecurityDoorChild: true),
                "Security Door child activates when isSecurity=true");
            Assert(!DoorRestorePolicy.ShouldActivateDoorCodeChild("Basic Door A", isSecurity: true, hasSecurityDoorChild: true),
                "Basic Door A hides when isSecurity=true");
            Assert(!DoorRestorePolicy.ShouldActivateDoorCodeChild("Door Quads", isSecurity: true, hasSecurityDoorChild: true),
                "Door Quads hides when isSecurity=true");
            Assert(!DoorRestorePolicy.ShouldActivateDoorCodeChild("Security Door", isSecurity: false, hasSecurityDoorChild: true),
                "Security Door child hides when isSecurity=false (pooled reuse)");
            Assert(DoorRestorePolicy.ShouldActivateDoorCodeChild("Basic Door A", isSecurity: false, hasSecurityDoorChild: true),
                "Basic Door A activates when isSecurity=false (pooled reuse)");
        }

        private static void TestOuterRoomPolicy()
        {
            Console.WriteLine("\n[TestOuterRoomPolicy]");

            // All 7 live /Standalone Rooms/* spawn anchors MUST be detected as Outer Rooms
            Assert(OuterRoomPolicy.IsOuterRoomPosition(-33.7814f, -1.328f, 10.1183f), "Root Hovel Shed Spawn detected");
            Assert(OuterRoomPolicy.IsOuterRoomPosition(-33.054f, -1.36f, 9.6161f), "Bomb Shelter Spwn detected");
            Assert(OuterRoomPolicy.IsOuterRoomPosition(-34.6082f, -1.368f, 10.6809f), "Schoolhouse Spwn detected");
            Assert(OuterRoomPolicy.IsOuterRoomPosition(-35.621f, -1.381f, 11.37f), "Trading Post Spwn detected");
            Assert(OuterRoomPolicy.IsOuterRoomPosition(-39.1633f, -2.338f, 13.8166f), "Standard Room Spwn (Monk Outer Room) detected");
            Assert(OuterRoomPolicy.IsOuterRoomPosition(-40.296f, -1.348f, 14.5873f), "Shrine Spwn detected");
            Assert(OuterRoomPolicy.IsOuterRoomPosition(-56.91f, -3.635f, 27.86f), "Tomb Spwn detected");

            // Manor grid rooms and parked pools MUST NOT be classified as Outer Rooms
            Assert(!OuterRoomPolicy.IsOuterRoomPosition(15f, 0f, 15f), "Manor A1 not Outer Room");
            Assert(!OuterRoomPolicy.IsOuterRoomPosition(35f, 0f, 15f), "Manor C1 (Entrance Hall) not Outer Room");
            Assert(!OuterRoomPolicy.IsOuterRoomPosition(35f, 0f, 95f), "Manor C9 (Antechamber) not Outer Room");
            Assert(!OuterRoomPolicy.IsOuterRoomPosition(-1000f, -1000f, -1000f), "Parked pool room not Outer Room");

            // Spawn anchor resolution (for retroactive recovery)
            Assert(OuterRoomPolicy.ResolveSpawnAnchorName("TOMB") == "Tomb Spwn", "TOMB -> Tomb Spwn");
            Assert(OuterRoomPolicy.ResolveSpawnAnchorName("SHRINE") == "Shrine Spwn", "SHRINE -> Shrine Spwn");
            Assert(OuterRoomPolicy.ResolveSpawnAnchorName("BOMB SHELTER") == "Bomb Shelter Spwn", "BOMB SHELTER -> Bomb Shelter Spwn");
            Assert(OuterRoomPolicy.ResolveSpawnAnchorName("TRADING POST") == "Trading Post Spwn", "TRADING POST -> Trading Post Spwn");
            Assert(OuterRoomPolicy.ResolveSpawnAnchorName("SCHOOLHOUSE") == "Schoolhouse Spwn", "SCHOOLHOUSE -> Schoolhouse Spwn");
            Assert(OuterRoomPolicy.ResolveSpawnAnchorName("TOOLSHED") == "Root Hovel Shed Spawn", "TOOLSHED -> Root Hovel Shed Spawn");
            Assert(OuterRoomPolicy.ResolveSpawnAnchorName("GARAGE") == "Standard Room Spwn", "Monk GARAGE -> Standard Room Spwn");

            // Outer Room Blueprint color badge mapping
            Assert(OuterRoomPolicy.ResolveOuterColorLabelChildName("<color=#0093ec>Blueprint,</color> Dead End, Outer Room") == "BLUE LABEL", "Blueprint -> BLUE LABEL");
            Assert(OuterRoomPolicy.ResolveOuterColorLabelChildName("<color=#6A6E7B>Blackprint,</color> Dead End, Outer Room") == "BLACK", "Blackprint -> BLACK");
            Assert(OuterRoomPolicy.ResolveOuterColorLabelChildName("<color=#...>Red Room,</color> Outer Room") == "Red Label", "Red Room -> Red Label");
            Assert(OuterRoomPolicy.ResolveOuterColorLabelChildName("Green Room, Outer Room") == "GREEN LABEL", "Green Room -> GREEN LABEL");
            Assert(OuterRoomPolicy.ResolveOuterColorLabelChildName("Shop, Outer Room") == "GOLD", "Shop -> GOLD");
            Assert(OuterRoomPolicy.ResolveOuterColorLabelChildName("Bedroom, Outer Room") == "VIOLET LABEL", "Bedroom -> VIOLET LABEL");
            Assert(OuterRoomPolicy.ResolveOuterColorLabelChildName("Hallway, Outer Room") == "ORANGE LABEL", "Hallway -> ORANGE LABEL");
        }

        private static void TestBlessingRestorePolicy()
        {
            Console.WriteLine("\n[TestBlessingRestorePolicy]");

            Assert(BlessingRestorePolicy.Classify("", false) == BlessingRestoreMode.NoBlessing, "Empty blessing + !curseMode -> NoBlessing");
            Assert(BlessingRestorePolicy.Classify("   ", false) == BlessingRestoreMode.NoBlessing, "Whitespace blessing -> NoBlessing");
            Assert(BlessingRestorePolicy.Classify("High Roller", false) == BlessingRestoreMode.ActiveBlessing, "High Roller -> ActiveBlessing");
            Assert(BlessingRestorePolicy.Classify("Monk", false) == BlessingRestoreMode.ActiveBlessing, "Monk -> ActiveBlessing");
            Assert(BlessingRestorePolicy.Classify("Curse", false) == BlessingRestoreMode.Curse, "Curse name -> Curse");
            Assert(BlessingRestorePolicy.Classify("", true) == BlessingRestoreMode.Curse, "curseMode=true -> Curse");

            Assert(BlessingRestorePolicy.ResolveBlessingBadgeChildName("High Roller") == "High Roller", "High Roller badge name exact");
            Assert(BlessingRestorePolicy.ResolveBlessingBadgeChildName("Berry Picker") == "Berry Picker", "Berry Picker badge name exact");
            Assert(BlessingRestorePolicy.ResolveBlessingBadgeChildName("Wanderer") == "Wanderer Text", "Legacy Wanderer -> Wanderer Text");
            Assert(BlessingRestorePolicy.ResolveBlessingBadgeChildName("Astrologer") == "Astrolger Text", "Legacy Astrologer -> Astrolger Text");
            Assert(BlessingRestorePolicy.ResolveBlessingBadgeChildName("Merchant") == "Merchant Text", "Legacy Merchant -> Merchant Text");

            Assert(BlessingRestorePolicy.IsRankBlessing("Wanderer"), "Wanderer is rank blessing");
            Assert(BlessingRestorePolicy.IsRankBlessing("Noble"), "Noble is rank blessing");
            Assert(!BlessingRestorePolicy.IsRankBlessing("High Roller"), "High Roller is not rank blessing");

            Assert(BlessingRestorePolicy.ResolveStatsLoggerEnumName("") == "None", "Empty -> None enum");
            Assert(BlessingRestorePolicy.ResolveStatsLoggerEnumName("High Roller") == "HighRoller", "High Roller -> HighRoller enum");
            Assert(BlessingRestorePolicy.ResolveStatsLoggerEnumName("Berry Picker") == "BerryPicker", "Berry Picker -> BerryPicker enum");
        }

        private static void TestShopStockPolicy()
        {
            Console.WriteLine("\n[TestShopStockPolicy]");

            Assert(ShopStockPolicy.IsShopEngine("COMMISSARY"), "COMMISSARY recognized as shop");
            Assert(ShopStockPolicy.IsShopEngine("KITCHEN"), "KITCHEN recognized as shop");
            Assert(ShopStockPolicy.IsShopEngine("GIFT SHOP"), "GIFT SHOP recognized as shop");
            Assert(ShopStockPolicy.IsShopEngine("SHOWROOM"), "SHOWROOM recognized as shop");
            Assert(ShopStockPolicy.IsShopEngine("BOOKSHOP"), "BOOKSHOP recognized as shop");
            Assert(ShopStockPolicy.IsShopEngine("LOCKSMITH"), "LOCKSMITH recognized as shop");
            Assert(ShopStockPolicy.IsShopEngine("THE ARMORY"), "THE ARMORY recognized as shop");
            Assert(ShopStockPolicy.IsShopEngine("ARMORY"), "Legacy ARMORY recognized as shop");
            Assert(ShopStockPolicy.IsShopEngine("TRADING POST"), "TRADING POST recognized as shop");
            Assert(!ShopStockPolicy.IsShopEngine("BEDROOM"), "BEDROOM is NOT a shop");

            Assert(ShopStockPolicy.IsShopCounterColliderName("Click Commissary Collider"), "Click Commissary Collider matched");
            Assert(ShopStockPolicy.IsShopCounterColliderName("Click Kitchen Collider"), "Click Kitchen Collider matched");
            Assert(ShopStockPolicy.IsShopCounterColliderName("Click Trading Post Collider"), "Click Trading Post Collider matched");
            Assert(ShopStockPolicy.IsShopCounterColliderName("Showroom Collider"), "Showroom Collider matched");
            Assert(!ShopStockPolicy.IsShopCounterColliderName("Door Collider"), "Door Collider not matched");
        }

        private static void TestRoomUpgradePolicy()
        {
            Console.WriteLine("\n[TestRoomUpgradePolicy]");

            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("BILLIARD ROOM") == "Upgrade Billiard", "BILLIARD ROOM -> Upgrade Billiard");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("Speakeasy") == "Upgrade Billiard", "Speakeasy -> Upgrade Billiard");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("MAIL ROOM") == "Upgrade Mailroom", "MAIL ROOM -> Upgrade Mailroom");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("SPARE ROOM") == "Upgrade Sparerroom", "SPARE ROOM -> Upgrade Sparerroom");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("Spare Bedroom") == "Upgrade Sparerroom", "Spare Bedroom -> Upgrade Sparerroom");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("PARLOR") == "Upgrade Parlor", "PARLOR -> Upgrade Parlor");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("Funeral Parlor") == "Upgrade Parlor", "Funeral Parlor -> Upgrade Parlor");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("NOOK") == "Upgrade Nook", "NOOK -> Upgrade Nook");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("Breakfast Nook") == "Upgrade Nook", "Breakfast Nook -> Upgrade Nook");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("GUEST BEDROOM") == "Upgrade Guest Bedroom", "GUEST BEDROOM -> Upgrade Guest Bedroom");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("Geist Bedroom") == "Upgrade Guest Bedroom", "Geist Bedroom -> Upgrade Guest Bedroom");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("CLOISTER") == "Upgrade Cloister", "CLOISTER -> Upgrade Cloister");
            Assert(RoomUpgradePolicy.ResolveUpgradeIntVarName("DEN") == null, "Non-upgradeable DEN -> null");
        }

        private static void TestDeepPickupAndDoorLeafRoundTrip()
        {
            Console.WriteLine("\n[TestDeepPickupAndDoorLeafRoundTrip]");

            // Non-standard door containers & leaf policies
            Assert(Array.IndexOf(DoorRestorePolicy.DoorContainerCandidates, "_GAMEPLAY/_Doors") >= 0, "Dovecote _GAMEPLAY/_Doors included");
            Assert(Array.IndexOf(DoorRestorePolicy.DoorContainerCandidates, "_GAMEPLAY/Y DOORS B") >= 0, "Vestibule _GAMEPLAY/Y DOORS B included");
            Assert(Array.IndexOf(DoorRestorePolicy.DoorContainerCandidates, "GamePlay/DOORS") >= 0, "Room 8 GamePlay/DOORS included");
            Assert(Array.IndexOf(DoorRestorePolicy.KnownDoorLeafChildNames, "Basic Door A") >= 0, "Basic Door A in KnownDoorLeafChildNames");
            Assert(Array.IndexOf(DoorRestorePolicy.KnownDoorLeafChildNames, "Industrial Door") >= 0, "Industrial Door in KnownDoorLeafChildNames");
            Assert(DoorRestorePolicy.IsDoorLeafCandidateName("Basic Door C"), "Basic Door C is door leaf candidate");
            Assert(!DoorRestorePolicy.IsDoorLeafCandidateName("Security Door"), "Security Door excluded from regular leaf candidates");

            // IsSavedOpenDoor covers State 7, State 9, unlocked Unfreeze, and rotated leaves
            Assert(DoorRestorePolicy.IsSavedOpenDoor(new DoorSnapshot { ActiveSelf = true, ActiveState = "State 7" }), "State 7 is open");
            Assert(DoorRestorePolicy.IsSavedOpenDoor(new DoorSnapshot { ActiveSelf = true, ActiveState = "State 9" }), "State 9 is open");
            Assert(DoorRestorePolicy.IsSavedOpenDoor(new DoorSnapshot { ActiveSelf = true, ActiveState = "Unfreeze", Locked = false }), "Unlocked Unfreeze is open");
            Assert(!DoorRestorePolicy.IsSavedOpenDoor(new DoorSnapshot { ActiveSelf = true, ActiveState = "Unfreeze", Locked = true }), "Locked Unfreeze is not open");
            Assert(DoorRestorePolicy.IsSavedOpenDoor(new DoorSnapshot { ActiveSelf = true, ActiveState = "Wait 2", DoorQuadsLocalRot = new QuatDto { X = 0, Y = 0.7f, Z = 0, W = 0.7f }, DoorLeafName = "Basic Door A" }),
                "Rotated Basic Door A leaf counts as open");

            // PickupSnapshot deep subtree & DoorSnapshot.DoorLeafName JSON round-trip
            var doc = new QuickSaveDocument();
            doc.WorldPickups.Add(new PickupSnapshot
            {
                Name = "TRUNK",
                ChildActives = new Dictionary<string, bool> { ["Trunk Code"] = true, ["Trunk Code/Clicl Blocker"] = true },
                DescendantFsms = new Dictionary<string, FsmObjectSnapshot>
                {
                    ["Trunk Code"] = new FsmObjectSnapshot
                    {
                        Path = "/__SYSTEM/Pickup Spawn Pools/TRUNK(Clone)/Trunk Code",
                        Fsms = new List<FsmComponentSnapshot> { new FsmComponentSnapshot { FsmName = "FSM", ActiveState = "Opened" } }
                    }
                },
                ChildLocalRotations = new Dictionary<string, QuatDto>
                {
                    ["Trunk Code/broken_trunk_rig"] = new QuatDto { X = 0.5f, Y = 0f, Z = 0f, W = 0.866f }
                }
            });
            doc.Layout.Rooms.Add(new SavedRoomSnapshot
            {
                Key = "C2#0",
                Name = "Vestibule",
                Doors = new List<DoorSnapshot>
                {
                    new DoorSnapshot { Name = "N Door", ActiveSelf = true, ActiveState = "State 7", DoorLeafName = "Door Y A" }
                }
            });

            string json = JsonSerializer.Serialize(doc, QuickSaveJson.Options);
            var back = JsonSerializer.Deserialize<QuickSaveDocument>(json, QuickSaveJson.Options);
            Assert(back?.WorldPickups?.Count == 1 && back.WorldPickups[0].DescendantFsms?.ContainsKey("Trunk Code") == true,
                "PickupSnapshot DescendantFsms round-trips cleanly");
            Assert(back.WorldPickups[0].ChildLocalRotations?.ContainsKey("Trunk Code/broken_trunk_rig") == true,
                "PickupSnapshot ChildLocalRotations round-trips cleanly");
            Assert(back.Layout?.Rooms?.Count == 1 && back.Layout.Rooms[0].Doors?[0].DoorLeafName == "Door Y A",
                "DoorSnapshot.DoorLeafName round-trips cleanly");
        }

        private static void TestGarageOrientationPolicy()
        {
            Console.WriteLine("\n[TestGarageOrientationPolicy]");

            Assert(GarageOrientationPolicy.IsGarageEngine("GARAGE"), "GARAGE matched");
            Assert(GarageOrientationPolicy.IsGarageEngine("Garage"), "Garage case-insensitive matched");
            Assert(!GarageOrientationPolicy.IsGarageEngine("DARKROOM"), "DARKROOM not Garage");

            // Fresh Manor Garage in PIERCE mode (drafted from B5 -> A5, settled at yaw 0°):
            // must spawn at pre-rotate yaw 90° so Garage/_NONSTATIC West Check -> State 2: Rotate activates PIERCE & rotates -90° back to 0°.
            Assert(Math.Abs(GarageOrientationPolicy.ResolvePreBeginSpawnYaw("GARAGE", 0f, isOuterRoom: false, garagePierce: true, fromPool: false) - 90f) < 0.01f,
                "Fresh Manor Garage PIERCE spawns at 90° before Begin");
            // Fresh Manor Garage in CREEP mode (drafted from A4 -> A5, yaw 0°): stays at 0° so W DeadEnd hits West edge sensor -> CREEP.
            Assert(Math.Abs(GarageOrientationPolicy.ResolvePreBeginSpawnYaw("GARAGE", 0f, isOuterRoom: false, garagePierce: false, fromPool: false) - 0f) < 0.01f,
                "Fresh Manor Garage CREEP spawns at 0° before Begin");
            // Pooled Garage (in-place QuickLoad): keeps savedYaw (EnsureGarageOrientation enforces PIERCE/CREEP directly).
            Assert(Math.Abs(GarageOrientationPolicy.ResolvePreBeginSpawnYaw("GARAGE", 0f, isOuterRoom: false, garagePierce: true, fromPool: true) - 0f) < 0.01f,
                "Pooled Garage keeps savedYaw");
            // Fresh Monk Outer Garage: spawns at savedYaw - 90° so Outerdraft -> Rotate 2 (+90°) lands on savedYaw.
            Assert(Math.Abs(GarageOrientationPolicy.ResolvePreBeginSpawnYaw("GARAGE", 124.23f, isOuterRoom: true, garagePierce: true, fromPool: false) - 34.23f) < 0.01f,
                "Fresh Outer Garage spawns at savedYaw - 90° before Begin");
            // Non-Garage room untouched
            Assert(Math.Abs(GarageOrientationPolicy.ResolvePreBeginSpawnYaw("PARLOR", 270f, isOuterRoom: false, garagePierce: true, fromPool: false) - 270f) < 0.01f,
                "Non-Garage room spawn yaw untouched");

            // Blueprint Map Tile direction variable
            Assert(GarageOrientationPolicy.ResolveMapTileDirectionVar("GARAGE", Rotation.Rotate0, garagePierce: true) == "WEST",
                "Garage PIERCE at Rotate0 maps to WEST tile texture");
            Assert(GarageOrientationPolicy.ResolveMapTileDirectionVar("GARAGE", Rotation.Rotate0, garagePierce: false) == "NORTH",
                "Garage CREEP at Rotate0 maps to NORTH tile texture");
            Assert(GarageOrientationPolicy.ResolveMapTileDirectionVar("DARKROOM", Rotation.Rotate90, garagePierce: false) == "EAST",
                "Standard room Rotate90 maps to EAST tile texture");

            // SyncAllDoors entry doorway direction
            Assert(GarageOrientationPolicy.ResolveEntryDoorLocalName("GARAGE", garagePierce: true) == "E Door",
                "Garage PIERCE entry doorway is local E Door (world East at yaw 0°)");
            Assert(GarageOrientationPolicy.ResolveEntryDoorLocalName("GARAGE", garagePierce: false) == "S Door",
                "Garage CREEP entry doorway is local S Door (world South at yaw 0°)");
            Assert(RoomHelper.GetDoorWorldDir(GarageOrientationPolicy.ResolveEntryDoorLocalName("GARAGE", garagePierce: true), 0f) == 1,
                "Garage PIERCE world entry dir at yaw 0° is East (1)");

            // SavedRoomSnapshot.GaragePierce JSON round-trip
            var doc = new QuickSaveDocument();
            doc.Layout.Rooms.Add(new SavedRoomSnapshot
            {
                Key = "A5#0",
                Name = "Garage",
                EngineName = "GARAGE",
                PrefabName = "Garage",
                Column = Column.A,
                Rank = Rank.R5,
                Rotation = Rotation.Rotate0,
                GaragePierce = true
            });
            string json = JsonSerializer.Serialize(doc, QuickSaveJson.Options);
            var back = JsonSerializer.Deserialize<QuickSaveDocument>(json, QuickSaveJson.Options);
            Assert(back?.Layout?.Rooms?.Count == 1 && back.Layout.Rooms[0].GaragePierce,
                "SavedRoomSnapshot.GaragePierce round-trips cleanly");
        }

        private static void TestAnimatorDiffPolicy()
        {
            Console.WriteLine("\n[TestAnimatorDiffPolicy]");

            // NormalizeTime clamps non-looping clips to [0, 1] and wraps looping clips to [0, 1)
            Assert(Math.Abs(AnimatorDiffPolicy.NormalizeTime(14.7f, isLoop: false) - 1f) < 0.001f, "Finished non-looping clip clamps to 1.0");
            Assert(Math.Abs(AnimatorDiffPolicy.NormalizeTime(-0.2f, isLoop: false) - 0f) < 0.001f, "Negative non-looping clip clamps to 0.0");
            Assert(Math.Abs(AnimatorDiffPolicy.NormalizeTime(0.45f, isLoop: false) - 0.45f) < 0.001f, "Mid-playback non-looping clip preserved");
            Assert(Math.Abs(AnimatorDiffPolicy.NormalizeTime(3.25f, isLoop: true) - 0.25f) < 0.001f, "Looping clip wraps modulo 1");
            Assert(Math.Abs(AnimatorDiffPolicy.NormalizeTime(float.NaN, isLoop: false) - 0f) < 0.001f, "NaN normalizes to 0");

            // ShouldEmitDiff: state hash change always emits (e.g. Garage Idle -> Open Garage)
            Assert(AnimatorDiffPolicy.ShouldEmitDiff(true, 111, 1f, true, 222, 1f, false),
                "State hash change emits Animator diff");
            // Looping idle in same state does NOT emit noisy per-frame diffs
            Assert(!AnimatorDiffPolicy.ShouldEmitDiff(true, 111, 0.1f, true, 111, 0.7f, true),
                "Looping clip in same state produces no spurious diff");
            // Non-looping clip staying finished at 1.0 does NOT emit diff
            Assert(!AnimatorDiffPolicy.ShouldEmitDiff(true, 111, 1f, true, 111, 1f, false),
                "Unchanged non-looping clip produces no diff");
            // Non-looping clip progressing from 0.0 -> 1.0 in same state DOES emit diff
            Assert(AnimatorDiffPolicy.ShouldEmitDiff(true, 111, 0f, true, 111, 1f, false),
                "Non-looping clip progress emits Animator diff");
            // Animator absent or hash 0 never emits
            Assert(!AnimatorDiffPolicy.ShouldEmitDiff(false, 0, 0f, false, 0, 0f, false),
                "Missing animator produces no diff");

            // NodeDiff AnimatorStateHash / AnimatorNormalizedTime JSON round-trip
            var doc = new QuickSaveDocument();
            doc.RoomDiffs["A5#0"] = new HierarchyDiffSnapshot
            {
                RootPath = "/__SYSTEM/Room Spawn Pools/Garage",
                Nodes = new List<NodeDiff>
                {
                    new NodeDiff
                    {
                        RelPath = "_GAMEPLAY/Garage Door L1",
                        AnimatorStateHash = -123456789,
                        AnimatorNormalizedTime = 1.0f
                    }
                }
            };
            string json = JsonSerializer.Serialize(doc, QuickSaveJson.Options);
            var back = JsonSerializer.Deserialize<QuickSaveDocument>(json, QuickSaveJson.Options);
            var nd = back?.RoomDiffs?["A5#0"]?.Nodes?[0];
            Assert(nd != null && nd.AnimatorStateHash == -123456789 && Math.Abs((nd.AnimatorNormalizedTime ?? 0f) - 1f) < 0.001f,
                "NodeDiff AnimatorStateHash & AnimatorNormalizedTime round-trip cleanly");
        }

        private static void TestPrefabResolutionPolicy()
        {
            Console.WriteLine("\n[TestPrefabResolutionPolicy]");

            // Root Bedroom prefab asset must strictly outscore nested child "Guest Bedroom/_GAMEPLAY/Guess Bedroom Effects/Bedroom"
            int nestedBedroom = PrefabResolutionPolicy.ScoreGenericPrefabCandidate(
                isAsset: true, isRoot: false, hasRoomComponent: false, childCount: 0);
            int rootBedroom = PrefabResolutionPolicy.ScoreGenericPrefabCandidate(
                isAsset: true, isRoot: true, hasRoomComponent: true, childCount: 5);
            Assert(rootBedroom > nestedBedroom, "Generic prefab resolution: root Bedroom strictly beats nested Guess Bedroom Effects/Bedroom");

            // Room prefab resolution must outright reject nested children inside other prefabs
            int nestedBedroomRoomScore = PrefabResolutionPolicy.ScoreRoomPrefabCandidate(
                isAsset: true, isRoot: false, hasRoomComponent: false, childCount: 0, isActiveInScene: false);
            int rootBedroomRoomScore = PrefabResolutionPolicy.ScoreRoomPrefabCandidate(
                isAsset: true, isRoot: true, hasRoomComponent: true, childCount: 5, isActiveInScene: false);
            int emptyNonRoomAssetScore = PrefabResolutionPolicy.ScoreRoomPrefabCandidate(
                isAsset: true, isRoot: true, hasRoomComponent: false, childCount: 0, isActiveInScene: false);
            int customTemplateScore = PrefabResolutionPolicy.ScoreRoomPrefabCandidate(
                isAsset: false, isRoot: false, hasRoomComponent: true, childCount: 6, isActiveInScene: false);
            int activePlacedRoomScore = PrefabResolutionPolicy.ScoreRoomPrefabCandidate(
                isAsset: false, isRoot: false, hasRoomComponent: true, childCount: 6, isActiveInScene: true);

            Assert(nestedBedroomRoomScore < 0, "Room prefab resolution rejects nested prefab child");
            Assert(emptyNonRoomAssetScore < 0, "Room prefab resolution rejects 0-child non-Room asset");
            Assert(rootBedroomRoomScore > customTemplateScore && customTemplateScore > 0,
                "Room prefab resolution accepts root vanilla Room prefab and inactive custom template (preferring root asset)");
            Assert(activePlacedRoomScore < 0, "Room prefab resolution rejects active live room in scene");

            // RoomEngineStateOverride guard: never overwrite valid matching Room Prefab; DO repair invalid or upgraded ones
            Assert(!PrefabResolutionPolicy.ShouldReplaceRoomEnginePrefab("Bedroom", currentIsValidRoomPrefab: true, "Bedroom"),
                "ShouldReplaceRoomEnginePrefab skips overwrite when valid Bedroom prefab already matches");
            Assert(PrefabResolutionPolicy.ShouldReplaceRoomEnginePrefab("Bedroom", currentIsValidRoomPrefab: false, "Bedroom"),
                "ShouldReplaceRoomEnginePrefab repairs corrupted nested Bedroom reference");
            Assert(PrefabResolutionPolicy.ShouldReplaceRoomEnginePrefab("Parlor", currentIsValidRoomPrefab: true, "Funeral Parlor"),
                "ShouldReplaceRoomEnginePrefab replaces prefab when upgraded to a different variant");
            Assert(!PrefabResolutionPolicy.ShouldReplaceRoomEnginePrefab("Bedroom", currentIsValidRoomPrefab: true, ""),
                "ShouldReplaceRoomEnginePrefab ignores empty desired name");

            // Prefab path split for nested prefab asset references
            Assert(!PrefabResolutionPolicy.TrySplitPrefabPath("Bedroom", out _, out _),
                "Root prefab spec does not split");
            Assert(PrefabResolutionPolicy.TrySplitPrefabPath("Guest Bedroom/_GAMEPLAY/Guess Bedroom Effects/Bedroom", out string root, out string rel)
                && root == "Guest Bedroom" && rel == "_GAMEPLAY/Guess Bedroom Effects/Bedroom",
                "Nested prefab spec splits cleanly into root and relative child path");
            Assert(!PrefabResolutionPolicy.TrySplitPrefabPath("/Bedroom", out _, out _),
                "Leading slash spec rejected");
            Assert(!PrefabResolutionPolicy.TrySplitPrefabPath("Bedroom/", out _, out _),
                "Trailing slash spec rejected");
        }
    }
}
