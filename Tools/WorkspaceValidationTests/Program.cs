using System.Buffers.Binary;
using System.Text;
using RpfPreview.Core;

// Run with dotnet run --project Tools/WorkspaceValidationTests -c Release.
// All files are generated in a temporary directory.
var directory = Directory.CreateTempSubdirectory("rpf-workspace-validation-");
try
{
    return Run(directory.FullName);
}
finally
{
    foreach (var child in directory.EnumerateDirectories())
    {
        foreach (var asset in child.EnumerateFiles()) asset.Delete();
        child.Delete();
    }
    foreach (var file in directory.EnumerateFiles()) file.Delete();
    directory.Delete();
}

static int Run(string directory)
{
    string source = Path.Combine(directory, "source.bin");
    File.WriteAllBytes(source, [0]);
    var workspace = ReplacementWorkspace.Create(Path.Combine(directory, "test.rpfproject"), source);

    string dds = Path.Combine(directory, "image.dds");
    WriteDds(dds, 2048, 1024, dx10: true);
    var image = workspace.Import(new("image.dds", 0, "texture"), dds, "Test");
    Require(image.Format == "DDS", "DX10 DDS format");

    WriteDds(dds, 4, 4, dx10: false);
    Require(DdsTextureReader.Inspect(File.ReadAllBytes(dds)).DxgiFormat == 71, "Legacy DDS format");
    Require(workspace.Import(new("legacy.dds", 0, "texture"), dds, "Test").Format == "DDS", "Legacy DDS import");
    WriteDds(dds, 4, 4, dx10: false, sizeAdjustment: -1);
    Reject(() => workspace.Import(new("image.dds", 0, "texture"), dds, "Test"), "truncated");
    WriteDds(dds, 4, 4, dx10: true, sizeAdjustment: 1);
    Reject(() => workspace.Import(new("image.dds", 0, "texture"), dds, "Test"), "trailing bytes");
    WriteDds(dds, 1, 1, dx10: true, sizeAdjustment: -5);
    Reject(() => workspace.Import(new("image.dds", 0, "texture"), dds, "Test"), "DX10 extension");

    WriteDds(dds, 1, 1, dx10: true);
    using (var file = File.OpenWrite(dds))
    {
        file.Position = 148;
        file.Write(new byte[] { 1, 2, 3, 255 });
    }
    var pixelAsset = workspace.Import(new("pixel.dds", 0, "texture"), dds, "Test");
    var pixels = DdsTextureReader.DecodeTexturePixels(File.ReadAllBytes(workspace.AssetPath(pixelAsset)));
    Require(pixels is { Width: 1, Height: 1 } && pixels.Bgra32.AsSpan().SequenceEqual(new byte[] { 3, 2, 1, 255 }),
        "staged DDS preserves decoded pixels");

    string text = Path.Combine(directory, "text.txt");
    using (var file = File.Create(text))
    {
        file.Write(Encoding.UTF8.GetBytes(new string('a', 4093) + "\U0001F642"));
        file.SetLength(4 * 1024 * 1024);
    }
    var document = workspace.Import(new("text.txt", 0, "text"), text, "Test");
    Require(document.Format == "UTF-8 text", "UTF-8 split across read boundaries");
    File.WriteAllBytes(text, [0x61, 0xF0, 0x9F]);
    Reject(() => workspace.Import(document.Target, text, "Test"), "valid UTF-8");
    File.WriteAllBytes(text, [0x61, 0xC0, 0xAF, 0x62]);
    Reject(() => workspace.Import(document.Target, text, "Test"), "valid UTF-8");

    var binary = workspace.Import(new("binary.bin", 0, "binary"), source, "Test");
    var reopened = ReplacementWorkspace.Load(workspace.ProjectPath);
    Require(reopened.Entries.Count == 5 && reopened.Find(image.Target) == image, "reopen workspace");
    long imageBytes = AllocatedForPath(reopened, image);
    long textBytes = AllocatedForPath(reopened, document);
    long binaryBytes = AllocatedForPath(reopened, binary);
    Console.WriteLine($"AssetPath managed allocation: DDS {imageBytes:N0} B, UTF-8 {textBytes:N0} B, binary {binaryBytes:N0} B");

    string managed = reopened.AssetPath(binary);
    File.WriteAllBytes(managed, [1]);
    Reject(() => reopened.AssetPath(binary), "SHA-256");
    Reject(() => ReplacementWorkspace.Load(workspace.ProjectPath), "SHA-256");
    Require(workspace.Find(image.Target) == image && workspace.Find(document.Target) == document,
        "invalid import preserves the prior replacement");

    const int LargeFileBudget = 1024 * 1024;
    const int SmallFileBudget = 32 * 1024;
    if (imageBytes >= LargeFileBudget || textBytes >= LargeFileBudget || binaryBytes >= SmallFileBudget)
    {
        Console.Error.WriteLine("Validation exceeded its managed allocation budget.");
        return 1;
    }

    Console.WriteLine("Workspace validation passed.");
    return 0;
}

static void WriteDds(string path, int width, int height, bool dx10, int sizeAdjustment = 0)
{
    var header = new byte[dx10 ? 148 : 128];
    "DDS "u8.CopyTo(header);
    WriteField(4, 124);
    WriteField(12, (uint)height);
    WriteField(16, (uint)width);
    WriteField(28, 1);
    WriteField(76, 32);
    WriteField(80, 4);
    WriteField(84, dx10 ? 0x30315844u : 0x31545844u);
    if (dx10)
    {
        WriteField(128, 28);
        WriteField(132, 3);
        WriteField(140, 1);
    }

    using var file = File.Create(path);
    file.Write(header);
    file.SetLength(header.Length + (dx10 ? width * height * 4 : 8) + sizeAdjustment);

    void WriteField(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(offset), value);
}

static long AllocatedForPath(ReplacementWorkspace workspace, ReplacementRecord record)
{
    GC.KeepAlive(workspace.AssetPath(record));
    long before = GC.GetAllocatedBytesForCurrentThread();
    GC.KeepAlive(workspace.AssetPath(record));
    return GC.GetAllocatedBytesForCurrentThread() - before;
}

static void Reject(Action operation, string message)
{
    try { operation(); }
    catch (InvalidDataException ex) when (ex.Message.Contains(message, StringComparison.Ordinal)) { return; }
    throw new InvalidOperationException($"Expected a validation failure containing '{message}'.");
}

static void Require(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}
