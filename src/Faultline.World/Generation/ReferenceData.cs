namespace Faultline.World.Generation;

/// <summary>
/// Fixed reference data for the fictional company. All names are invented. Order matters: the generator
/// indexes into these lists, so reordering them changes generated worlds and requires a generator version bump.
/// </summary>
internal static class ReferenceData
{
    public const string CompanyName = "Halden Components s.r.o.";
    public const string CompanyDomain = "halden-components.cz";
    public const string PurchasingMailbox = "purchasing@halden-components.cz";
    public const string AccountsPayableMailbox = "ap@halden-components.cz";

    /// <summary>Exchange rate used only to derive CZK base prices. Integer, so no floating point is involved.</summary>
    public const int CzkPerEur = 25;

    public sealed record SupplierSeed(string Name, string Country, string Domain, string SkuPrefix);

    // Two near-identical names (Novák Pohony / Novák Pohony Slovakia) are deliberate: they are realistic
    // and are used later by the ambiguous-instruction scenario.
    public static readonly IReadOnlyList<SupplierSeed> Suppliers =
    [
        new("Dvořák Ložiska s.r.o.", "CZ", "dvorak-loziska.cz", "DL"),
        new("Hrubeš & syn spol. s r.o.", "CZ", "hrubes.cz", "HS"),
        new("Novák Pohony s.r.o.", "CZ", "novak-pohony.cz", "NP"),
        new("Novák Pohony Slovakia s.r.o.", "SK", "novak-pohony.sk", "NPS"),
        new("Moravská spojovací technika a.s.", "CZ", "mst-spoj.cz", "MST"),
        new("Těsnění Vlček s.r.o.", "CZ", "tesneni-vlcek.cz", "TV"),
        new("Elektro Kubíček s.r.o.", "CZ", "elektro-kubicek.cz", "EK"),
        new("Šimek Hydraulika s.r.o.", "CZ", "simek-hydraulika.cz", "SH"),
        new("Kovo Bláha s.r.o.", "CZ", "kovoblaha.cz", "KB"),
        new("Považská ložisková s.r.o.", "SK", "povazska-loziskova.sk", "PL"),
        new("Brandauer Antriebstechnik GmbH", "DE", "brandauer-antrieb.de", "BA"),
        new("Hollweg Dichtungen GmbH", "DE", "hollweg-dichtungen.de", "HD"),
        new("Steinkamp Normteile GmbH & Co. KG", "DE", "steinkamp-normteile.de", "SN"),
        new("Rautenberg Hydraulik GmbH", "DE", "rautenberg-hydraulik.de", "RH"),
        new("Pichler Fluidtechnik GmbH", "AT", "pichler-fluid.at", "PF"),
        new("Ebner Kabel & Stecker GmbH", "AT", "ebner-kabel.at", "EKS"),
        new("Wójcik Narzędzia Sp. z o.o.", "PL", "wojcik-narzedzia.pl", "WN"),
        new("Zakłady Mechaniczne Lisowski S.A.", "PL", "zm-lisowski.pl", "ZML"),
        new("Ferraresi Guarnizioni S.r.l.", "IT", "ferraresi-guarnizioni.it", "FG"),
        new("Van Delden Transmissie B.V.", "NL", "vandelden-transmissie.nl", "VDT"),
    ];

    public static readonly IReadOnlyList<string> Colleagues =
    [
        "Jana Horáková", "Petr Svoboda", "Lucie Černá", "Martin Procházka", "Tereza Kučerová", "Ondřej Veselý",
    ];

    /// <summary>A product category: how names are built, the unit, and the price range in EUR minor units.</summary>
    public sealed record Category(string Name, int Scale, int MinPriceMinor, int MaxPriceMinor, int Weight);

    // Scale 4 for cheap parts priced per piece (fasteners): realistic, and an edge case for rounding.
    public static readonly IReadOnlyList<Category> Categories =
    [
        new("Bearings", 2, 160, 3_600, 20),
        new("Fasteners", 4, 350, 9_000, 25),
        new("Seals", 2, 12, 2_400, 15),
        new("Hydraulic fittings", 2, 180, 6_500, 15),
        new("Cables", 2, 45, 1_900, 10),
        new("Belts", 2, 420, 8_800, 10),
        new("Lubricants", 2, 850, 48_500, 5),
    ];

    public static readonly IReadOnlyList<string> BearingSuffixes = ["-2RS", "-ZZ", "", "-2RS C3"];
    public static readonly IReadOnlyList<(string Code, int D, int OuterD, int B)> Bearings =
    [
        ("6200", 10, 30, 9), ("6201", 12, 32, 10), ("6202", 15, 35, 11), ("6203", 17, 40, 12),
        ("6204", 20, 47, 14), ("6205", 25, 52, 15), ("6206", 30, 62, 16), ("6207", 35, 72, 17),
        ("6208", 40, 80, 18), ("6305", 25, 62, 17), ("6306", 30, 72, 19), ("6310", 50, 110, 27),
        ("22210", 50, 90, 23), ("NU 206", 30, 62, 16), ("7205 B", 25, 52, 15),
    ];

    public static readonly IReadOnlyList<string> FastenerTypes =
    [
        "Hex bolt DIN 933", "Hex nut DIN 934", "Socket head cap screw DIN 912", "Washer DIN 125", "Spring washer DIN 127",
        "Countersunk screw DIN 7991", "Threaded rod DIN 975",
    ];

    public static readonly IReadOnlyList<string> Threads = ["M4", "M5", "M6", "M8", "M10", "M12", "M16", "M20"];
    public static readonly IReadOnlyList<string> FastenerFinish = ["8.8 zinc plated", "A2 stainless", "10.9 black", "A4 stainless"];

    public static readonly IReadOnlyList<string> SealMaterials = ["NBR 70", "FKM 75", "EPDM 70", "Silicone 60"];
    public static readonly IReadOnlyList<string> HoseFittings = ["DKOL", "DKOS", "CEL", "BSP", "JIC"];
    public static readonly IReadOnlyList<string> CableTypes = ["H07RN-F", "CYKY-J", "LiYCY", "NYM-J"];
    public static readonly IReadOnlyList<string> CableCores = ["3G1,5", "3G2,5", "4G4", "5G1,5", "5G6", "7G1"];
    public static readonly IReadOnlyList<string> BeltProfiles = ["SPA", "SPB", "SPZ", "XPA", "A", "B"];
    public static readonly IReadOnlyList<string> Lubricants =
    [
        "Bearing grease NLGI 2, 18 kg pail", "Hydraulic oil HLP 46, 20 l", "Gear oil CLP 220, 20 l",
        "Food-grade grease H1 NLGI 2, 400 g cartridge", "Chain spray PTFE, 400 ml",
    ];

    public static readonly IReadOnlyList<string> PaymentTermsForeign = ["30", "45", "60"];
    public static readonly IReadOnlyList<string> Incoterms = ["DAP Praha", "FCA", "EXW", "DDP Praha"];
}
