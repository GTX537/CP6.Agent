using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Probe;

internal sealed record Fence(int RecoveryGeneration, int IdentityEpoch, int AssignmentEpoch, int ExecutionEpoch, int AuthorityEpoch);
internal sealed record TicketClaims(string Iss, string Sub, string Tenant, string Aud, string Act, string Scope, string Approval,
    string Digest, string Jti, long Iat, long Exp, Fence Fence);
internal sealed record TicketHeader(string Alg, string Typ, string Kid);

internal sealed class TicketSigner(Process worker, ECDsa publicKey) : IAsyncDisposable
{
    internal static readonly TicketHeader Header = new("ES256", "cp6-agent-ticket+jws", "test-v1");
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private const DSASignatureFormat Format = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;

    internal static async Task<TicketSigner> Start(string schema)
    {
        var worker = Child("ticket-signer", schema);
        try
        {
            var ready = await Read(worker);
            Expect(ready?.StartsWith("public|", StringComparison.Ordinal) == true, "接收独立签发进程的临时验证公钥");
            var encoded = Convert.FromBase64String(ready![7..]);
            var publicKey = ECDsa.Create();
            publicKey.ImportSubjectPublicKeyInfo(encoded, out var consumed);
            Expect(consumed == encoded.Length && publicKey.KeySize == 256, "ES256 测试验证材料");
            return new(worker, publicKey);
        }
        catch
        {
            if (!worker.HasExited)
                worker.Kill();
            worker.Dispose();
            throw;
        }
    }

    internal static async Task Serve(string schema)
    {
        ValidateSchema(schema);
        // 私钥只在签发子进程内生成和使用，验证端只接收公开验证材料。
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Console.WriteLine("public|" + Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()));
        while (await Console.In.ReadLineAsync() is { } input)
            Console.WriteLine(Encode(signer.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, Format)));
    }

    internal async Task<string> Sign(TicketClaims claims, TicketHeader? header = null)
    {
        var input = Encode(JsonSerializer.SerializeToUtf8Bytes(header ?? Header, Wire)) +
            "." + Encode(JsonSerializer.SerializeToUtf8Bytes(claims, Wire));
        await worker.StandardInput.WriteLineAsync(input);
        var signature = await Read(worker);
        Expect(signature is not null && Decode(signature).Length == 64, "签发子进程返回 ES256 JOSE 长度");
        return input + "." + signature;
    }

    internal TicketClaims? Verify(string compact, string keyVersion)
    {
        if (compact.Length > 4096 || compact.Split('.') is not [var head, var body, var signature])
            return null;
        try
        {
            if (Canonical<TicketHeader>(head) != Header || keyVersion != Header.Kid)
                return null;
            var bytes = Decode(signature);
            if (bytes.Length != 64 || !publicKey.VerifyData(Encoding.ASCII.GetBytes(head + "." + body), bytes, HashAlgorithmName.SHA256, Format))
                return null;
            return Canonical<TicketClaims>(body);
        }
        catch (FormatException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static T? Canonical<T>(string encoded)
    {
        var data = Decode(encoded);
        var value = JsonSerializer.Deserialize<T>(data, Wire);
        return value is not null && data.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(value, Wire)) ? value : default;
    }

    private static string Encode(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Decode(string encoded)
    {
        if (encoded.Length == 0)
            throw new FormatException("JWS 分段缺失");
        var normalized = encoded.Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(normalized.PadRight((normalized.Length + 3) / 4 * 4, '='));
        if (Encode(bytes) != encoded)
            throw new FormatException("需要规范化的 Base64URL");
        return bytes;
    }

    public async ValueTask DisposeAsync()
    {
        publicKey.Dispose();
        try
        {
            if (!worker.HasExited)
                await Finish(worker);
        }
        finally
        {
            if (!worker.HasExited)
                worker.Kill();
            worker.Dispose();
        }
    }
}
