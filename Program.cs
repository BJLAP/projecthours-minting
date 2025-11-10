// Program.cs (net8.0) — NO top-level statements
using CardanoSharp.Wallet;
using CardanoSharp.Wallet.Extensions;
using CardanoSharp.Wallet.Extensions.Models;
using CardanoSharp.Wallet.Extensions.Models.Transactions;
using CardanoSharp.Wallet.Models.Addresses;
using CardanoSharp.Wallet.Models.Keys;
using CardanoSharp.Wallet.Models.Transactions;
using CardanoSharp.Wallet.TransactionBuilding;
using CardanoSharp.Wallet.Utilities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;
using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var app = builder.Build();

        string BLOCKFROST_PROJECT_ID = Environment.GetEnvironmentVariable("BLOCKFROST_PROJECT_ID") ?? "<PREPROD_BLOCKFROST_PROJECT_ID>";
        string BLOCKFROST_BASE = "https://cardano-preprod.blockfrost.io/api/v0";

        app.MapGet("/health", () => Results.Ok(new { ok = true }));

        app.MapPost("/mint", async (HttpContext ctx, CancellationToken ct) =>
        {
            var json = await new System.IO.StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync();
            var req = JsonConvert.DeserializeObject<MintRequest>(json);
            if (req is null) return Results.BadRequest("Invalid JSON.");

            if (string.IsNullOrWhiteSpace(req.IssuerAddress) ||
                string.IsNullOrWhiteSpace(req.Recipient) ||
                string.IsNullOrWhiteSpace(req.PolicyId) ||
                string.IsNullOrWhiteSpace(req.AssetName) ||
                req.Qty == 0 ||
                (string.IsNullOrWhiteSpace(req.IssuerSkey) && string.IsNullOrWhiteSpace(req.IssuerSkeyCborHex)) ||
                string.IsNullOrWhiteSpace(req.PolicySkeyCborHex))
                return Results.BadRequest("Missing fields.");

            try
            {
                // --- keys
                var issuerPrv = !string.IsNullOrWhiteSpace(req.IssuerSkey)
                    ? Bech32ToPrivateKey(req.IssuerSkey!)
                    : FromCborHex(req.IssuerSkeyCborHex!);
                var policyPrv = FromCborHex(req.PolicySkeyCborHex!);

                var issuerPub = issuerPrv.GetPublicKey(false);
                var policyPub = policyPrv.GetPublicKey(false);

                // --- chain info
                var utxos = await GetUtxosAsync(BLOCKFROST_BASE, BLOCKFROST_PROJECT_ID, req.IssuerAddress!, ct);
                if (utxos.Length == 0) return Results.Problem("Issuer has no UTxOs.", statusCode: 400);
                var latestSlot = await GetLatestSlotAsync(BLOCKFROST_BASE, BLOCKFROST_PROJECT_ID, ct);

                // --- naive coin selection + fee
                const ulong MIN_ADA = 2_000_000;
                const ulong FEE_BUF = 300_000;
                var picked = SelectInputs(utxos, MIN_ADA + FEE_BUF);
                ulong inLovelace = picked.Aggregate(0UL, (sum, u) => sum + GetLovelace(u));
                if (inLovelace < MIN_ADA + FEE_BUF) return Results.Problem("Insufficient lovelace.", statusCode: 400);
                ulong fee = FEE_BUF;
                ulong change = inLovelace - MIN_ADA - fee;

                // --- policy (single-key native script)
                var policyKeyHash = HashUtility.Blake2b224(policyPub.Key); // 28 bytes
                var policyScript = ScriptAllBuilder.Create
                    .SetScript(NativeScriptBuilder.Create.SetKeyHash(policyKeyHash))
                    .Build();
                var policyIdBytes = policyScript.GetPolicyId(); // byte[]

                // --- token bundle
                var assetNameBytes = Encoding.UTF8.GetBytes(req.AssetName!);
                var tokenBundle = TokenBundleBuilder.Create
                    .AddToken(policyIdBytes, assetNameBytes, (uint)req.Qty);

                // --- tx body builder
                var bodyBuilder = TransactionBodyBuilder.Create;

                foreach (var u in picked)
                    bodyBuilder = bodyBuilder.AddInput(u.TxHash, (uint)u.OutputIndex);

                bodyBuilder = bodyBuilder.AddOutput(new Address(req.Recipient!), MIN_ADA, tokenBundle);

                if (change > 0)
                    bodyBuilder = bodyBuilder.AddOutput(new Address(req.IssuerAddress!), change);

                bodyBuilder = bodyBuilder
                    .SetTtl((uint)(latestSlot + 3600))
                    .SetFee(fee);

                // --- witnesses
                var witnesses = TransactionWitnessSetBuilder.Create
                    .AddVKeyWitness(issuerPub, issuerPrv)
                    .AddVKeyWitness(policyPub, policyPrv);
                // If your 5.1 build exposes it and your policy requires it, you can also include:
                //    .AddNativeScript(policyScript);

                // --- assemble (pass the builder, not the built body)
                var tx = TransactionBuilder.Create
                    .SetBody(bodyBuilder)
                    .SetWitnesses(witnesses)
                    .Build();

                var txid = await SubmitAsync(BLOCKFROST_BASE, BLOCKFROST_PROJECT_ID, tx.Serialize(), ct);
                return Results.Ok(new { txid });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.Message, statusCode: 500);
            }
        });

        await app.RunAsync();
    }

    // ===== Models & helpers =====

    public record MintRequest(
        string? IssuerAddress,
        string? Recipient,
        string? PolicyId,
        string? AssetName,
        ulong Qty,
        string? IssuerSkey,
        string? IssuerSkeyCborHex,
        string? PolicySkeyCborHex
    );

    public sealed class BfAmount { public string? Unit { get; set; } public string? Quantity { get; set; } }
    public sealed class BfUtxo
    {
        public string TxHash { get; set; } = "";
        public int OutputIndex { get; set; }
        public System.Collections.Generic.List<BfAmount>? Amount { get; set; }
    }

    private sealed class BfLatestBlock { public ulong slot { get; set; } }

    static async Task<BfUtxo[]> GetUtxosAsync(string baseUrl, string projectId, string bech32Addr, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
        http.DefaultRequestHeaders.Add("project_id", projectId);
        var resp = await http.GetAsync($"/addresses/{bech32Addr}/utxos?count=100", ct);
        resp.EnsureSuccessStatusCode();
        var txt = await resp.Content.ReadAsStringAsync();
        return JsonConvert.DeserializeObject<BfUtxo[]>(txt) ?? Array.Empty<BfUtxo>();
    }

    static async Task<ulong> GetLatestSlotAsync(string baseUrl, string projectId, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
        http.DefaultRequestHeaders.Add("project_id", projectId);
        var resp = await http.GetAsync("/blocks/latest", ct);
        resp.EnsureSuccessStatusCode();
        var parsed = JsonConvert.DeserializeObject<BfLatestBlock>(await resp.Content.ReadAsStringAsync());
        if (parsed is null) throw new InvalidOperationException("Failed to parse /blocks/latest.");
        return parsed.slot;
    }

    static async Task<string> SubmitAsync(string baseUrl, string projectId, byte[] cbor, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
        http.DefaultRequestHeaders.Add("project_id", projectId);
        using var content = new ByteArrayContent(cbor);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/cbor");
        var resp = await http.PostAsync("/tx/submit", content, ct);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"submit failed: {body}");
        return body.Trim('"', '\n', '\r', ' ');
    }

    static ulong GetLovelace(BfUtxo u) =>
        (ulong)(u.Amount?.Where(a => string.Equals(a.Unit, "lovelace", StringComparison.OrdinalIgnoreCase))
                         .Select(a => long.Parse(a.Quantity!))
                         .DefaultIfEmpty(0)
                         .Sum() ?? 0);

    static System.Collections.Generic.List<BfUtxo> SelectInputs(System.Collections.Generic.IEnumerable<BfUtxo> utxos, ulong target)
    {
        var list = new System.Collections.Generic.List<BfUtxo>();
        ulong sum = 0;
        foreach (var u in utxos.OrderByDescending(GetLovelace))
        {
            list.Add(u); sum += GetLovelace(u);
            if (sum >= target) break;
        }
        if (sum < target) throw new InvalidOperationException("Not enough lovelace.");
        return list;
    }

    // ---- Bech32 ed25519_sk → PrivateKey ----
    static PrivateKey Bech32ToPrivateKey(string bech32Sk)
    {
        const string cs = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
        int pos = bech32Sk.LastIndexOf('1');
        if (pos < 1) throw new FormatException("Invalid bech32 (no sep).");
        var data = bech32Sk[(pos + 1)..];
        var five = data.Select(ch =>
        {
            int i = cs.IndexOf(ch);
            if (i < 0) throw new FormatException($"Invalid bech32 char '{ch}'");
            return i;
        }).ToArray();
        var bytes = ConvertBits(five, 5, 8, false).ToArray();
        if (bytes.Length == 33 && bytes[0] == 0x00) bytes = bytes.Skip(1).ToArray();
        if (bytes.Length == 32) return new PrivateKey(bytes, Array.Empty<byte>());
        if (bytes.Length == 64) return new PrivateKey(bytes.Take(32).ToArray(), bytes.Skip(32).Take(32).ToArray());
        for (int i = 0; i + 32 <= bytes.Length; i++)
        {
            var cand = bytes.Skip(i).Take(32).ToArray();
            if (cand.Any(b => b != 0)) return new PrivateKey(cand, Array.Empty<byte>());
        }
        throw new FormatException($"Unsupported bech32 payload length: {bytes.Length}");
    }

    static System.Collections.Generic.IEnumerable<byte> ConvertBits(int[] data, int fromBits, int toBits, bool pad)
    {
        int acc = 0, bits = 0, maxv = (1 << toBits) - 1;
        foreach (var v in data)
        {
            if (v < 0 || (v >> fromBits) != 0) throw new ArgumentException("Invalid data value");
            acc = (acc << fromBits) | v; bits += fromBits;
            while (bits >= toBits)
            {
                bits -= toBits; yield return (byte)((acc >> bits) & maxv);
            }
        }
        if (pad && bits > 0) yield return (byte)((acc << (toBits - bits)) & maxv);
        else
        {
            if (bits >= fromBits) throw new ArgumentException("Excess padding");
            if (((acc << (toBits - bits)) & maxv) != 0) throw new ArgumentException("Non-zero padding");
        }
    }

    // ---- cborHex 5820/5840 → PrivateKey ----
    static PrivateKey FromCborHex(string cborHex)
    {
        if (string.IsNullOrWhiteSpace(cborHex)) throw new ArgumentNullException(nameof(cborHex));
        if (cborHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) cborHex = cborHex[2..];
        if (cborHex.Length % 2 != 0) throw new ArgumentException("Invalid hex length.");

        var cbor = new byte[cborHex.Length / 2];
        for (int i = 0; i < cbor.Length; i++) cbor[i] = Convert.ToByte(cborHex.Substring(i * 2, 2), 16);

        if (cbor.Length < 2 || cbor[0] != 0x58) throw new InvalidOperationException("Unexpected CBOR (expect 0x58).");
        int len = cbor[1];
        if (cbor.Length != 2 + len) throw new InvalidOperationException("CBOR length mismatch.");

        if (len == 0x20) return new PrivateKey(cbor.Skip(2).Take(32).ToArray(), Array.Empty<byte>());
        if (len == 0x40)
        {
            var key = cbor.Skip(2).Take(32).ToArray();
            var cc = cbor.Skip(34).Take(32).ToArray();
            return new PrivateKey(key, cc);
        }
        throw new NotSupportedException($"Unsupported key size 0x{len:X2}");
    }
}
