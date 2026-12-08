using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using CP6.Agent.Infrastructure;
using CP6.Platform.AspNetCore;
using CP6.Platform.AspNetCore.HttpV2;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static M0Environment;

internal static class HttpChecks
{
    internal static async Task Run(M0Environment env, string schema)
    {
        var owner = new HttpOwnerFixture(env, schema);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/dispatch", owner.Dispatch);
        app.MapGet("/original", owner.Read);
        app.MapPost("/redirect", (HttpContext context) =>
        {
            Interlocked.Increment(ref owner.Redirects);
            context.Response.StatusCode = 307;
            context.Response.Headers.Location = "/dispatch";
        });
        app.MapGet("/generic", () => Interlocked.Increment(ref owner.Generic) == 1 ?
            Results.StatusCode(503) : Results.Ok());
        await app.StartAsync();

        var address = new Uri(app.Urls.Single());
        var services = new ServiceCollection();
        services.AddHttpClient("m0-generic")
            .AddCp6HttpResilience(new Cp6HttpV2Profile("m0-generic", Cp6HttpOperationKind.IdempotentRead,
                Cp6HttpRetryMode.OwnerProvenIdempotent, retryAttempts: 1, jitterRatio: 0));
        using var provider = services.BuildServiceProvider();
        using var generic = provider.GetRequiredService<IHttpClientFactory>().CreateClient("m0-generic");
        using var genericResponse = await generic.GetAsync(new Uri(address, "/generic"));
        Check(genericResponse.IsSuccessStatusCode && owner.Generic == 2, "Platform HTTP V2 读请求自动重试");

        using var sender = new AgentOwnerTransport(new(address, "/dispatch"), new(address, "/original"), TimeSpan.FromSeconds(4));
        using var redirected = new AgentOwnerTransport(new(address, "/redirect"), new(address, "/original"), TimeSpan.FromSeconds(4));
        var registered = 0;
        var future = DateTimeOffset.UtcNow.AddMinutes(1);
        var originalBody = Encoding.UTF8.GetBytes("{\"value\":1}");
        var changedBody = Encoding.UTF8.GetBytes("{\"value\":2}");
        var writer = new AuthenticationHeaderValue("Probe", owner.Writer);
        var reader = new AuthenticationHeaderValue("Probe", owner.Reader);
        var unauthorized = new AuthenticationHeaderValue("Probe", "revoked-fixture");
        async Task<AgentHttpObservation> Send(string intent, ReadOnlyMemory<byte> body)
        {
            registered++;
            return await sender.SendOnceAsync(intent, body, writer, future);
        }

        var a = await Send("before-commit", originalBody);
        Check(a.StatusCode is null && owner.Dispatches == 1 && owner.Reads == 0, "写入连接断开不触发内部回查或补发");
        var missing = await sender.ReadOriginalAsync("before-commit", reader);
        Check(missing.StatusCode == HttpStatusCode.NotFound && missing.Body.IsEmpty && owner.Dispatches == 1, "404 查询仍待核实");

        var b = await Send("after-commit", originalBody);
        Check(b.StatusCode is null && owner.Dispatches == 2 && owner.Reads == 1, "提交后断线仍单次发送");
        var recovered = await sender.ReadOriginalAsync("after-commit", reader);
        Check(recovered.StatusCode == HttpStatusCode.OK && recovered.Body.Span.SequenceEqual(originalBody), "授权的不同主体以 GET 取回原字节");
        var denied = await sender.ReadOriginalAsync("after-commit", unauthorized);
        Check(denied.StatusCode == HttpStatusCode.Forbidden && denied.Body.IsEmpty, "无读取授权不披露");
        Check((await Send("stable", originalBody)).StatusCode == HttpStatusCode.Created, "首次稳定操作");
        var duplicate = await Send("stable", originalBody);
        Check(duplicate.StatusCode == HttpStatusCode.OK && duplicate.Body.Span.SequenceEqual(originalBody), "同租户 Owner Intent 同摘要取原回执");
        Check((await Send("stable", changedBody)).StatusCode == HttpStatusCode.Conflict, "同键不同摘要拒绝");
        Check(owner.Dispatches == registered && owner.Reads == 3, "专用链实际请求数等于显式派发和回查");
        await Reject<InvalidOperationException>(() => sender.SendOnceAsync("expired", originalBody, writer, DateTimeOffset.UtcNow.AddSeconds(-1)), "过期待发送拒绝");
        Check(owner.Dispatches == registered, "过期授权零发送");
        Check((await redirected.SendOnceAsync("redirect", originalBody, writer, future)).StatusCode == HttpStatusCode.TemporaryRedirect &&
              owner.Redirects == 1 && owner.Dispatches == registered, "不跟随变更后的目的地址");
        await using var source = env.Source(TestDb, Runtime);
        await using var db = await source.OpenAsync();
        Check((long?)await Sql(db, $"SELECT count(*) FROM {schema}.intent_guard") == 2 &&
              (long?)await Sql(db, $"SELECT count(*) FROM {schema}.intent_effect") == 2 &&
              (long?)await Sql(db, $"SELECT count(*) FROM {schema}.intent_effect WHERE intent_id='stable'") == 1, "模拟 Owner 的回执与效果同事务，稳定键仅一个效果");
        Pass($"HTTP-V2 通用读取请求={owner.Generic}，Agent POST={owner.Dispatches}，显式 GET={owner.Reads}，未跟随重定向={owner.Redirects}，模拟效果=2");
        await app.StopAsync();
    }

    private sealed class HttpOwnerFixture(M0Environment env, string schema)
    {
        private readonly Guid tenant = Guid.NewGuid();
        internal string Writer { get; } = Guid.NewGuid().ToString("N");
        internal string Reader { get; } = Guid.NewGuid().ToString("N");
        internal int Dispatches;
        internal int Reads;
        internal int Generic;
        internal int Redirects;

        internal async Task Dispatch(HttpContext context)
        {
            Interlocked.Increment(ref Dispatches);
            if (context.Request.Headers.Authorization.ToString() != "Probe " + Writer)
            {
                context.Response.StatusCode = 403;
                return;
            }
            var intent = context.Request.Headers["Idempotency-Key"].ToString();
            using var input = new MemoryStream();
            await context.Request.Body.CopyToAsync(input, context.RequestAborted);
            var body = input.ToArray();
            var digest = Convert.ToHexStringLower(SHA256.HashData(body));
            await using var source = env.Source(TestDb, Runtime);
            await using var db = await source.OpenAsync();
            await using var tx = await db.BeginTransactionAsync();
            await using var guard = new NpgsqlCommand($"""
                INSERT INTO {schema}.intent_guard VALUES (@tenant,'probe-owner',@intent,@hash,@result)
                ON CONFLICT (tenant_id, owner_id, intent_id) DO NOTHING
                """, db, tx);
            Bind(guard, intent);
            guard.Parameters.AddWithValue("hash", digest);
            guard.Parameters.AddWithValue("result", body);
            if (await guard.ExecuteNonQueryAsync() == 0)
            {
                var original = await Original(db, tx, intent);
                await tx.RollbackAsync();
                context.Response.StatusCode = original?.Hash == digest ? 200 : 409;
                if (context.Response.StatusCode == 200)
                    await context.Response.Body.WriteAsync(original!.Value.Body);
                return;
            }

            await using var effect = new NpgsqlCommand(
                $"INSERT INTO {schema}.intent_effect VALUES (@tenant,'probe-owner',@intent)", db, tx);
            Bind(effect, intent);
            await effect.ExecuteNonQueryAsync();
            if (intent == "before-commit")
            {
                await tx.RollbackAsync();
                context.Abort();
                return;
            }

            await tx.CommitAsync();
            if (intent == "after-commit")
            {
                context.Abort();
                return;
            }
            context.Response.StatusCode = 201;
            await context.Response.Body.WriteAsync(body);
        }

        internal async Task Read(HttpContext context)
        {
            Interlocked.Increment(ref Reads);
            if (context.Request.Headers.Authorization.ToString() != "Probe " + Reader)
            {
                context.Response.StatusCode = 403;
                return;
            }
            await using var source = env.Source(TestDb, Runtime);
            await using var db = await source.OpenAsync();
            await using var tx = await db.BeginTransactionAsync();
            await Sql(db, "SET TRANSACTION READ ONLY", tx);
            var original = await Original(db, tx, context.Request.Headers["Idempotency-Key"].ToString());
            context.Response.StatusCode = original.HasValue ? 200 : 404;
            if (original.HasValue)
                await context.Response.Body.WriteAsync(original.Value.Body);
        }

        private async Task<(string Hash, byte[] Body)?> Original(NpgsqlConnection db, NpgsqlTransaction tx, string intent)
        {
            await using var query = new NpgsqlCommand($"""
                SELECT input_hash, receipt FROM {schema}.intent_guard
                WHERE tenant_id=@tenant AND owner_id='probe-owner' AND intent_id=@intent
                """, db, tx);
            Bind(query, intent);
            await using var row = await query.ExecuteReaderAsync();
            return await row.ReadAsync() ? (row.GetString(0), row.GetFieldValue<byte[]>(1)) : null;
        }

        private void Bind(NpgsqlCommand command, string intent)
        {
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("intent", intent);
        }
    }
}
