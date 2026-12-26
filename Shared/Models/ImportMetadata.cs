using System.Collections.Generic;

namespace Imperial2030.Shared.Models
{
    public class ImportMetadata
    {
        public int ImportedCount { get; set; }
        public List<ImportUnitInfo> Units { get; set; } = new();
        // Personal cash contributed by the controller when treasury did not cover the full import cost
        // (Imperial-2030-Rules.pdf p.7 "Separate Funds"). Null when treasury covered all imported units.
        public int? PersonalContribution { get; set; }
    }

    public class ImportUnitInfo
    {
        public UnitType UnitType { get; set; }
        public string TerritoryId { get; set; } = string.Empty;
        public string TerritoryName { get; set; } = string.Empty;
    }
}
