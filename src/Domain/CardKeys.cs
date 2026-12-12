namespace StrataTray.Domain
{
    static class CardKeys
    {
        public static readonly string[] Default = { "speed", "gpu", "vram", "context" };

        // Matches CardDefs.All order so incomplete MiniCards arrays pad identically to Step 0.
        public static readonly string[] All =
        {
            "speed", "prefill", "gpu", "vram", "temp", "power",
            "pcie", "cpu", "disk", "ram", "context"
        };
    }
}
