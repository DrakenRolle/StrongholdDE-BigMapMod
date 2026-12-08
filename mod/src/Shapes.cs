using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BigMapMod
{
    /// <summary>
    /// What the preloader found out about the game's code before the game started: IL fingerprints of the game methods
    /// that hooks were written for, the methods that use certain instructions, signatures, and what the preloader did
    /// about the sprite pools. The preloader computes the values with Mono.Cecil on the assembly it hands to the game
    /// (ShapeScan.cs) and passes them in the environment variable BIGMAP_SHAPES; the Bridge parses them in its static
    /// constructor (Bridge.Shapes). Free of game, Unity and Cecil references: compiled into the Bridge, the preloader
    /// patcher and the tests.
    ///
    /// Format of BIGMAP_SHAPES: "shapes1;key=value;key=value;..." - entries separated by ';', key and value separated by
    /// the first '='. Neither may contain ';' or a line break, a key no '='. Keys:
    ///   M:Type.Method        IlShape hash (16 hex digits) of the method's IL, see ShapeScan.cs for the canonical text
    ///   U:Type|instruction   the methods of Type (nested types included) that contain that canonical instruction line,
    ///                        "Type::Method" sorted ordinally, joined with ','; empty: none
    ///   S:Type.Method        signature "ReturnType(ParamType,...)" with full type names
    ///   F:Type.Field         full type name of the field
    ///   pools                "general,org": the preloader sized the sprite pools at start (fallback); "!failed": it
    ///                        could not; absent: pools unchanged
    /// A value that starts with '!' is a finding of the preloader instead of a value ("!missing", "!ambiguous 2").
    /// Nested types are written Outer/Inner. A few thousand characters for the checks below (the shapetest prints the
    /// length; the pool fallback adds about 20; Windows allows 32767 characters per variable).
    /// </summary>
    public sealed class ShapeSet
    {
        public const string Version = "shapes1";

        private readonly List<string> keys = new List<string>();
        private readonly Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);

        public int Count { get { return keys.Count; } }

        public IList<string> Keys { get { return keys.AsReadOnly(); } }

        /// <summary>The value, or null if the preloader did not hand one over.</summary>
        public string Get(string key)
        {
            string v;
            return key != null && values.TryGetValue(key, out v) ? v : null;
        }

        /// <summary>Sets a value (replaces an earlier one). Throws for characters the format cannot carry.</summary>
        public void Set(string key, string value)
        {
            if (string.IsNullOrEmpty(key) || key.IndexOf('=') >= 0 || Bad(key) || value == null || Bad(value))
                throw new ArgumentException("not representable in " + Version + ": " + key + "=" + value);
            if (!values.ContainsKey(key))
                keys.Add(key);
            values[key] = value;
        }

        private static bool Bad(string s)
        {
            return s.IndexOf(';') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0 || s.IndexOf('\0') >= 0;
        }

        public string Format()
        {
            StringBuilder sb = new StringBuilder(Version);
            foreach (string k in keys)
                sb.Append(';').Append(k).Append('=').Append(values[k]);
            return sb.ToString();
        }

        /// <summary>The inverse of Format. Null for anything malformed or of another version (then nothing counts as verified).</summary>
        public static ShapeSet Parse(string s)
        {
            if (string.IsNullOrEmpty(s))
                return null;
            string[] parts = s.Split(';');
            if (parts[0] != Version)
                return null;
            ShapeSet set = new ShapeSet();
            for (int i = 1; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                if (eq <= 0)
                    return null;
                string key = parts[i].Substring(0, eq);
                if (set.values.ContainsKey(key))
                    return null;
                set.keys.Add(key);
                set.values[key] = parts[i].Substring(eq + 1);
            }
            return set;
        }
    }

    /// <summary>
    /// The checks the hooks need before they are installed, with the values pinned for the game version the hooks were
    /// written for (computed offline by work/limits/int_shapes/shapetest with the preloader's own code, Mono.Cecil of
    /// BepInEx/core, on the game's Assembly-CSharp after the preloader's changes). The preloader computes every key that
    /// appears here (ShapeScan.Compute); the plugin asks Problem(Bridge.Shapes, measure) before it installs a hook.
    /// </summary>
    public static class GameShapes
    {
        /// <summary>TileView: lazy dirty-tile scan.</summary>
        public const string LazyScan = "LazyScan";
        /// <summary>TileView: lazy object filter.</summary>
        public const string LazyFilter = "LazyFilter";
        /// <summary>PoolGrow: sprite pools that grow on demand.</summary>
        public const string Pools = "Pools";
        /// <summary>TileView: terrain rows hidden with forceRenderingOff instead of switched off (KeepRowMeshes).</summary>
        public const string RowMeshes = "RowMeshes";
        /// <summary>TileView: incremental object container filter (needs LazyFilter's checks as well).</summary>
        public const string ObjectFilter = "ObjectFilter";
        /// <summary>FarFreeze: animations stand still far out (FreezeAnimationsScale).</summary>
        public const string FarFreeze = "FarFreeze";
        /// <summary>RowGroups: terrain rows grouped in sorting order at the far zoom (GroupRows).</summary>
        public const string RowGroups = "RowGroups";
        /// <summary>TileView: at most N terrain rows redrawn per frame far out (TileRedrawRowsPerFrame; needs LazyScan's checks as well).</summary>
        public const string TileBudget = "TileBudget";
        /// <summary>RadarUpload: the radar texture is only uploaded when its bytes changed (RadarOnlyWhenChanged).</summary>
        public const string RadarUpload = "RadarUpload";

        /// <summary>Every measure the preloader reports at start ("fingerprints: X verified"); each hook checks its own again.</summary>
        public static readonly string[] Measures = { LazyScan, LazyFilter, Pools, RowMeshes, ObjectFilter, FarFreeze, TileBudget, RadarUpload, RowGroups };

        /// <summary>Key of the preloader's pool fallback ("general,org" or "!failed").</summary>
        public const string PoolsKey = "pools";

        /// <summary>measure, key, pinned value</summary>
        public static readonly string[,] Checks =
        {
            // the methods TileView replaces or wraps, as the preloader patcher leaves them (constants -> Bridge fields)
            { LazyScan, "M:TilemapManager.endTileRefresh", "3aae481f34d2f391" },
            { LazyScan, "M:TilemapManager.triggerTMTileRefresh", "728ff92bdf9e44bb" },
            { LazyScan, "M:TilemapManager.clearAllDirty", "a4d8bb7152604c96" },
            // these three are all that touch the grid (it is private and only ever loaded, never passed on)
            { LazyScan, "U:TilemapManager|ldfld TilemapManager::dirtyTiles", "TilemapManager::clearAllDirty,TilemapManager::endTileRefresh,TilemapManager::triggerTMTileRefresh" },
            { LazyScan, "U:TilemapManager|ldflda TilemapManager::dirtyTiles", "" },
            { LazyScan, "U:TilemapManager|stfld TilemapManager::dirtyTiles", "TilemapManager::.ctor" },

            { LazyFilter, "M:ObjectPool.filterRows", "c13e23468428b8f6" },
            { LazyFilter, "M:ObjectPool/PoolRow.SetActive", "6858174c0dac9dd8" },
            // filterRows only looks at the containers' isActive, and nothing but filterRows changes it
            { LazyFilter, "U:ObjectPool|stfld PoolRow::isActive", "PoolRow::.ctor,PoolRow::SetActive" },
            { LazyFilter, "U:ObjectPool|callvirt PoolRow::SetActive", "ObjectPool::filterRows" },
            { LazyFilter, "U:ObjectPool|call PoolRow::SetActive", "" },
            { LazyFilter, "U:ObjectPool|newobj PoolRow::.ctor", "ObjectPool::setupPoolRows" },
            { LazyFilter, "U:ObjectPool|stfld ObjectPool::ContainerRows", "ObjectPool::.ctor" },

            // PoolGrow's prefix and the methods whose work it repeats (not changed by the preloader patcher)
            // (the reflection version gave c83aa238554fda50: the method has "ldc.r4 0", now written as IEEE bits)
            { Pools, "M:ObjectPool.GetObjectForType", "3665631b11d4d69a" },
            { Pools, "M:ObjectPool.poolThisObject", "9a13553a4a1c3c47" },
            { Pools, "M:ObjectPool.fillObjectPools", "fea43289e7147787" },
            // what PoolGrow.Hook looks the members up by
            { Pools, "S:ObjectPool.GetObjectForType", "UnityEngine.GameObject(System.Int32,System.String,System.Int32,System.Int32)" },
            { Pools, "S:ObjectPool.poolThisObject", "System.Void(System.Int32,UnityEngine.GameObject,System.Int32,System.Int32,System.Int32)" },
            { Pools, "F:ObjectPool.Entries", "ObjPoolEntry[,]" },

            // KeepRowMeshes: the method TileView replaces, and ResetTilemap, whose copy of the rows' active state it prepares
            { RowMeshes, "M:TilemapManager.filterRows", "8858c55e853f2fe9" },
            { RowMeshes, "M:TilemapManager.ResetTilemap", "fb07dfb1ef0b4e08" },
            // nothing else switches rows or reads their state; the game never touches forceRenderingOff / maxFrameAge
            { RowMeshes, "U:TilemapManager|ldfld TilemapManager::rowTileMapsVisible", "TilemapManager::ResetTilemap,TilemapManager::filterRows" },
            { RowMeshes, "U:TilemapManager|stfld TilemapManager::rowTileMapsVisible", "TilemapManager::.ctor" },
            { RowMeshes, "U:TilemapManager|stfld TilemapManager::rowTileMaps", "TilemapManager::ResetTilemap" },
            { RowMeshes, "U:TilemapManager|callvirt GameObject::SetActive", "TilemapManager::GenerateTileMaps,TilemapManager::ResetTilemap,TilemapManager::filterRows" },
            { RowMeshes, "U:TilemapManager|callvirt GameObject::get_activeSelf", "TilemapManager::ResetTilemap,TilemapManager::endTileRefresh" },
            { RowMeshes, "U:TilemapManager|callvirt Renderer::set_forceRenderingOff", "" },
            { RowMeshes, "U:TilemapManager|callvirt TilemapRenderer::set_maxFrameAge", "" },
            { RowMeshes, "U:GameMap|ldfld TilemapManager::rowTileMaps", "" },

            // IncrementalObjectFilter (with LazyFilter's checks): AddObj gets a postfix; setupPoolRows gives chunk k the
            // columns 20k..20k+19 and makes every container
            { ObjectFilter, "M:ObjectPool/PoolRow.AddObj", "82418d5904f2c5f7" },
            { ObjectFilter, "M:ObjectPool.setupPoolRows", "d1dd5409370997a7" },
            { ObjectFilter, "U:ObjectPool|stfld PoolRow::columnStartID", "ObjectPool::setupPoolRows,PoolRow::.ctor" },
            { ObjectFilter, "U:ObjectPool|stfld PoolRow::columnEndID", "ObjectPool::setupPoolRows,PoolRow::.ctor" },
            // only AddObj puts objects into a container (nobody else gets hold of one), in ObjectPool only getPoolCount reads
            // activeSelf. Outside ObjectPool a container can only be reached as the parent of an object in it (GameMap.addUpdateFly
            // reads transform.parent.gameObject.activeSelf of a fly): such a container is not empty, so its GameObject is right.
            { ObjectFilter, "U:ObjectPool|ldfld PoolRow::parentObj", "ObjectPool::getPoolCount,ObjectPool::setupPoolRows,PoolRow::AddObj,PoolRow::SetActive" },
            { ObjectFilter, "U:ObjectPool|stfld PoolRow::parentObj", "ObjectPool::setupPoolRows" },
            { ObjectFilter, "U:ObjectPool|ldfld ObjectPool::ContainerRows", "ObjectPool::GetObjectForType,ObjectPool::IsContainerActive,ObjectPool::filterRows,ObjectPool::getPoolCount,ObjectPool::moveRow,ObjectPool::poolThisObject,ObjectPool::setupPoolRows" },
            { ObjectFilter, "U:ObjectPool|callvirt GameObject::get_activeSelf", "ObjectPool::getPoolCount" },
            // what TileView's accessors are made for
            { ObjectFilter, "F:ObjectPool.ContainerRows", "ObjectPool/PoolRow[]" },
            { ObjectFilter, "F:ObjectPool/PoolRow.isActive", "System.Boolean" },
            { ObjectFilter, "F:ObjectPool/PoolRow.parentObj", "UnityEngine.GameObject" },

            // FarFreeze decides by the camera scale (getZoom); its default lies below the smallest scale of the game's
            // own zoom table (Zoom: 0.125 ... 4 by zoom position, the map-locked camera stops at 0.25 or 0.5)
            { FarFreeze, "M:PerfectPixelWithZoom.getZoom", "c784b3690c6e3550" },
            { FarFreeze, "M:PerfectPixelWithZoom.Zoom", "ba4495d8afbdc706" },
            { FarFreeze, "M:PerfectPixelWithZoom.adjustZoom", "871cae797311a7b2" },

            // TileRedrawRowsPerFrame: a tile whose refresh waits shows its newest state when it comes: GetTileData reads
            // everything from the tile at that moment, chevronChanged is only read (and cleared) by endTileRefresh, a tile's
            // row and column never change, so an entry keeps naming the same tile
            { TileBudget, "M:gameTile.GetTileData", "b2b08a955149f1ed" },
            { TileBudget, "U:GameMap|ldfld GameMapTile::chevronChanged", "" },
            { TileBudget, "U:TilemapManager|ldfld GameMapTile::chevronChanged", "TilemapManager::endTileRefresh" },
            { TileBudget, "U:gameTile|ldfld GameMapTile::chevronChanged", "" },
            { TileBudget, "U:GameMap|stfld GameMapTile::row", "GameMap::createRowsAndTiles" },
            { TileBudget, "U:GameMap|stfld GameMapTile::column", "GameMap::createRowsAndTiles" },
            // only setGameCoordMapping marks the whole map (map start, rotation): its postfix lets the next scan redraw all
            { TileBudget, "M:GameMap.setGameCoordMapping", "aa56fc9cb7c2d5a8" },
            { TileBudget, "U:GameMap|call GameMap::setGameCoordMapping", "GameMap::finishPendingRotate,GameMap::setupMapLayers" },
            { TileBudget, "U:GameMap|callvirt TilemapManager::triggerTMTileRefresh", "GameMap::processTestMap,GameMap::setGameCoordMapping,GameMap::setMouseTile" },

            // RadarOnlyWhenChanged: the method the prefix replaces, the only writers of the buffer field and of the texture
            { RadarUpload, "M:GameMap.ApplyRadarMap", "b176f66a29981af2" },
            { RadarUpload, "M:GameMap.wipeRadar", "784433612debb953" },
            { RadarUpload, "U:GameMap|stfld GameMap::lastRadarMap", "GameMap::ApplyRadarMap,GameMap::processTestMap" },
            { RadarUpload, "U:GameMap|stfld GameMap::radarTexture", "GameMap::CreateRadarTextureAndSprite,GameMap::SetRadarTexturePixelSize" },
            { RadarUpload, "U:GameMap|ldfld GameMap::radarTexture", "GameMap::ApplyRadarMap,GameMap::CreateRadarTextureAndSprite,GameMap::SetRadarTexturePixelSize,GameMap::getRadarTexture,GameMap::wipeRadar" },
            { RadarUpload, "U:GameMap|callvirt Texture2D::SetPixelData", "GameMap::ApplyRadarMap,GameMap::DEBUG_ShowRadarPreview,GameMap::wipeRadar" },
            { RadarUpload, "F:GameMap.radarTexture", "UnityEngine.Texture2D" },
            { RadarUpload, "F:GameMap.lastRadarMap", "System.Byte[]" },

            // GroupRows: GenerateTileMaps is the only writer of the rows' order (row * 49 through Bridge.SetSort, after
            // ResetTilemap, which gets a prefix); nothing reads an order back or moves a row tilemap
            { RowGroups, "M:TilemapManager.GenerateTileMaps", "62d1d2d1ca3234b1" },
            { RowGroups, "M:TilemapManager.ResetTilemap", "fb07dfb1ef0b4e08" },
            { RowGroups, "U:TilemapManager|call Bridge::SetSort", "TilemapManager::GenerateTileMaps" },
            { RowGroups, "U:TilemapManager|call Bridge::SetSortTop", "" },
            { RowGroups, "U:TilemapManager|call Bridge::GetSort", "" },
            { RowGroups, "U:TilemapManager|callvirt Renderer::set_sortingOrder", "" },
            { RowGroups, "U:TilemapManager|callvirt Transform::set_position", "" },
            { RowGroups, "U:TilemapManager|callvirt Transform::set_localPosition", "" },
            { RowGroups, "U:GameMap|callvirt Renderer::set_sortingOrder", "" },
            { RowGroups, "U:GameMap|call Bridge::GetSort", "" },
            { RowGroups, "U:GameMap|call Bridge::SetSortTop", "GameMap::createMouseCursors,GameMap::processTestMap" },
            // the objects' orders row * 49 + 1..48 (and the cursors' top orders): every method that writes one
            { RowGroups, "U:GameMap|call Bridge::SetSort", "GameMap::addUpdateBuildingAnim,GameMap::addUpdateChimp,GameMap::addUpdateFly,GameMap::addUpdateOrg,GameMap::addUpdatePixie,GameMap::addUpdateWallFillin,GameMap::addUpdateWhiteCap,GameMap::interpChimp" },
            { RowGroups, "M:GameMap.addUpdateChimp", "2c25372feb78aa0a" },
            { RowGroups, "M:GameMap.interpChimp", "446e27d98e0c8968" },
            { RowGroups, "M:GameMap.addUpdateFly", "b8c233b28aee4d9f" },
            { RowGroups, "M:GameMap.addUpdateOrg", "96da19a21f893a16" },
            { RowGroups, "M:GameMap.addUpdateWhiteCap", "7674b0e90640e2c0" },
            { RowGroups, "M:GameMap.addUpdateBuildingAnim", "ebb14757bd637edf" },
            { RowGroups, "M:GameMap.addUpdateWallFillin", "959e8ac4fa0b666e" },
            { RowGroups, "M:GameMap.addUpdatePixie", "46876d4ae4c45115" },
            { RowGroups, "M:GameMap.createMouseCursors", "71dc37a13483ac87" },
            // getSpritePosVector gives objects z = 200 + y
            { RowGroups, "M:GameMap.getSpritePosVector", "56813202724302ad" },
            { RowGroups, "M:PerfectPixelWithZoom.getZoom", "c784b3690c6e3550" },
        };

        /// <summary>Every key the preloader has to compute, in the order of Checks (each once).</summary>
        public static List<string> Keys()
        {
            List<string> k = new List<string>();
            for (int i = 0; i < Checks.GetLength(0); i++)
            {
                if (!k.Contains(Checks[i, 1]))
                    k.Add(Checks[i, 1]);
            }
            return k;
        }

        /// <summary>
        /// Null when every check of the measure has its pinned value in the set; otherwise what differs, in the words of
        /// the warnings the hooks always wrote ("X looks different than expected (hash)", "'line' is used by ..., expected ...").
        /// A missing set or value means "not verified".
        /// </summary>
        public static string Problem(ShapeSet set, string measure)
        {
            if (set == null)
                return "the preloader handed over no IL fingerprints (BIGMAP_SHAPES missing or malformed: is BepInEx/patchers/BigMapMod.Patcher.dll of the same version as the plugin?)";
            List<string> problems = new List<string>();
            for (int i = 0; i < Checks.GetLength(0); i++)
            {
                if (Checks[i, 0] != measure)
                    continue;
                string key = Checks[i, 1], expected = Checks[i, 2], actual = set.Get(key);
                if (actual == expected)
                    continue;
                string what = key.Substring(2);
                what = what.Substring(what.LastIndexOf('/') + 1);        // "ObjectPool/PoolRow.SetActive" -> "PoolRow.SetActive"
                if (actual == null)
                    problems.Add(what + ": not verified by the preloader (no value)");
                else if (key.StartsWith("M:", StringComparison.Ordinal))
                    problems.Add(what + " looks different than expected (" + actual + ")");
                else if (key.StartsWith("U:", StringComparison.Ordinal))
                    problems.Add("'" + key.Substring(key.IndexOf('|') + 1) + "' is used by " + actual.Replace(",", ", ") + ", expected " + expected.Replace(",", ", "));
                else
                    problems.Add(what + " is " + actual + ", expected " + expected);
            }
            return problems.Count == 0 ? null : string.Join("; ", problems.ToArray());
        }

        /// <summary>The pool sizes the preloader set at start (general, org), or null if it did not.</summary>
        public static int[] PoolsAtStart(ShapeSet set)
        {
            string v = set != null ? set.Get(PoolsKey) : null;
            if (v == null || v.StartsWith("!", StringComparison.Ordinal))
                return null;
            string[] p = v.Split(',');
            int g, o;
            if (p.Length != 2 || !int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out g) ||
                !int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out o))
                return null;
            return new[] { g, o };
        }
    }
}
