using System;
using System.Collections.Generic;

namespace RevitMCP.Core.PlanData
{
    // plan_data.json 正規化後的資料。全部是純 C#（不參考 RevitAPI），
    // 讓檢查與收點邏輯能在 tests/RevitMCP.Tests.PlanData 不開 Revit 就測。
    // 距離單位一律 mm；點是 [x, y] 兩個元素的陣列。

    public sealed class PlanGrid
    {
        public string Id = "";
        public string Name = "";
        public double[] P1;
        public double[] P2;
        public bool Inferred;
        public string Note = "";
    }

    public sealed class PlanColumn
    {
        public string Id = "";
        public string Type = "";
        /// <summary>"structural" 或 "architectural"</summary>
        public string Kind = "structural";
        public double[] Center;
        public double? WidthMm;
        public double? DepthMm;
        public double RotationDeg;
        /// <summary>頂部樓層名稱；沒給就用 HeightMm（再沒給就用整層牆高）當頂部偏移。</summary>
        public string TopLevel = "";
        public double? HeightMm;
        public bool Inferred;
        public string Note = "";
    }

    public sealed class PlanWall
    {
        public string Id = "";
        public string Type = "";
        public double? ThicknessMm;
        public double[] P1;
        public double[] P2;
        public double BaseOffsetMm;
        public double? HeightMm;
        public bool Flip;
        public bool Structural;
        public bool Inferred;
        public string Note = "";
    }

    public sealed class PlanOpening
    {
        public string Id = "";
        public string HostWall = "";
        /// <summary>"Doors" 或 "Windows"</summary>
        public string Category = "Doors";
        public string Type = "";
        /// <summary>開口中心沿宿主牆中心線到 p1 的距離。</summary>
        public double OffsetFromP1Mm;
        public double? WidthMm;
        public double? HeightMm;
        /// <summary>窗台高（樓層標高到窗底）。門忽略。</summary>
        public double? SillHeightMm;
        public bool FacingFlip;
        public bool HandFlip;
        public bool Inferred;
        public string Note = "";
        /// <summary>收進牆段內、可能超出牆段等放置說明，由正規化步驟填。</summary>
        public string PlacementNote = "";
    }

    public sealed class PlanRoom
    {
        public string Id = "";
        public string Name = "";
        public string Number = "";
        public double[] Center;
        public double? AreaM2;
        public bool Inferred;
        public string Note = "";
    }

    public sealed class PlanFloor
    {
        public string Id = "";
        public string Type = "";
        public double? ThicknessMm;
        public List<double[]> Boundary = new List<double[]>();
        public bool Inferred;
        public string Note = "";
    }

    public sealed class PlanDropped
    {
        public string Kind = "";
        public string Id = "";
        public string Reason = "";
    }

    public sealed class PreparedPlan
    {
        public string Level = "";
        public double? LevelElevationMm;
        public double HeightMm;
        public bool HeightDefaulted;
        public double SnapMm;
        public double MinWallMm;
        public bool SkipInferred;

        /// <summary>type_map：類別（walls/doors/windows/columns/floors）→ 圖面代號 → 專案類型名稱。</summary>
        public Dictionary<string, Dictionary<string, string>> TypeMap =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        public List<string> Conflicts = new List<string>();
        public List<string> Notes = new List<string>();

        public List<PlanGrid> Grids = new List<PlanGrid>();
        public List<PlanColumn> Columns = new List<PlanColumn>();
        public List<PlanWall> Walls = new List<PlanWall>();
        public List<PlanOpening> Openings = new List<PlanOpening>();
        public List<PlanRoom> Rooms = new List<PlanRoom>();
        public List<PlanFloor> Floors = new List<PlanFloor>();

        public List<PlanDropped> Dropped = new List<PlanDropped>();
        /// <summary>有端點被收成同一點（含柱、樓板角點收到牆端）。</summary>
        public bool SnapMoved;
        /// <summary>被收到另一道牆中心線上的 T 形接頭端點說明。</summary>
        public List<string> TJunctions = new List<string>();
    }

    /// <summary>JSON 沒通過檢查。Errors 逐條列出原因；一條都沒修好之前不會改模型。</summary>
    public sealed class PlanDataException : Exception
    {
        public IReadOnlyList<string> Errors { get; }

        public PlanDataException(IEnumerable<string> errors)
            : this(new List<string>(errors))
        {
        }

        private PlanDataException(List<string> errors)
            : base(string.Join("\n", errors))
        {
            Errors = errors;
        }
    }
}
