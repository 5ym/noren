namespace Noren.Services;

/// <summary>
/// QR の読み取りに配る zxing-wasm の URL (Program.cs が配り、StaffScan.cshtml が data-* で scan.ts に渡す)。
/// ファイルはビルドが出力の zxing/ に置く (Noren.csproj の FetchZxingWasm)
/// </summary>
public static class Zxing
{
    public const string RequestPath = "/vendor/zxing";
    public const string ReaderScript = RequestPath + "/iife/reader/index.js";
    public const string ReaderWasm = RequestPath + "/reader/zxing_reader.wasm";
}
