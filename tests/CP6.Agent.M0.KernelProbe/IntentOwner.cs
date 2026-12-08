using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;
using static Probe;

internal sealed class IntentOwner(NpgsqlDataSource source, string schema)
{
    internal static async Task Serve(string schema)
    {
        ValidateSchema(schema);
        await using var source = Source(TenantA);
        var owner = new IntentOwner(source, schema);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/probe/owner-a/dispatch", owner.Dispatch);
        app.MapGet("/probe/owner-a/original", owner.ReadOriginal);
        await app.StartAsync();
        Console.WriteLine("owner|" + app.Urls.Single());
        await Console.In.ReadLineAsync();
        await app.StopAsync();
    }

    private async Task Dispatch(HttpContext context)
    {
        await CountRequest("POST");
        var authorization = context.Request.Headers.Authorization.ToString();
        const string writer = "Probe synthetic-writer.";
        if (!authorization.StartsWith(writer, StringComparison.Ordinal) ||
            !int.TryParse(authorization.AsSpan(writer.Length), out var round) || round <= 0)
        {
            context.Response.StatusCode = 403;
            return;
        }

        var intent = Key(context);
        using var input = new MemoryStream();
        await context.Request.Body.CopyToAsync(input);
        var body = input.ToArray();
        await using var db = await source.OpenConnectionAsync();
        await using var tx = await db.BeginTransactionAsync();
        var permitted = await Scalar<bool>(db, $"""
            SELECT NOT sealed AND state='DispatchRegistered' FROM {schema}.intent_round
            WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent AND round_no=@round FOR UPDATE
            """, tx, ("intent", intent), ("round", round));
        if (!permitted)
        {
            context.Response.StatusCode = 409;
            return;
        }
        var digest = await Scalar<byte[]>(db, $"""
            SELECT digest FROM {schema}.intent_key WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent
            """, tx, ("intent", intent));
        if (digest is null || !CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(body)))
        {
            context.Response.StatusCode = 409;
            return;
        }

        await Write(db, $"""
            INSERT INTO {schema}.owner_effect VALUES ('A','owner-a',@intent,@round,@body);
            INSERT INTO {schema}.owner_receipt VALUES ('A','owner-a',@intent,@round,@body)
            """, tx, ("intent", intent), ("round", round), ("body", body));
        if (intent == "before" && round == 1)
            Environment.Exit(73); // 确认数据库提交前退出整个模拟 Owner 进程。

        await tx.CommitAsync();
        if (intent == "after")
            Environment.Exit(74); // 确认数据库提交后、返回 HTTP 回执前退出进程。

        context.Response.StatusCode = 201;
        await context.Response.Body.WriteAsync(body);
    }

    private async Task ReadOriginal(HttpContext context)
    {
        await CountRequest("GET");
        if (context.Request.Headers.Authorization.ToString() != "Probe synthetic-read-a")
        {
            context.Response.StatusCode = 403;
            return;
        }
        await using var db = await source.OpenConnectionAsync();
        await using var tx = await db.BeginTransactionAsync();
        await Exec(db, "SET TRANSACTION READ ONLY", tx);
        var receipt = await Scalar<byte[]>(db, $"""
            SELECT receipt FROM {schema}.owner_receipt WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent
            """, tx, ("intent", Key(context)));
        context.Response.StatusCode = receipt is null ? 404 : 200;
        if (receipt is not null)
            await context.Response.Body.WriteAsync(receipt);
    }

    private async Task CountRequest(string method)
    {
        await using var db = await source.OpenConnectionAsync();
        await Write(db, $"INSERT INTO {schema}.actual_http VALUES (@method)", null, ("method", method));
    }

    private static string Key(HttpContext context) => context.Request.Headers["Idempotency-Key"].ToString();

    internal static async Task<T?> Scalar<T>(NpgsqlConnection db, string sql, NpgsqlTransaction? tx,
        params (string Name, object Value)[] parameters)
    {
        await using var command = Command(db, sql, tx, parameters);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    internal static async Task<int> Write(NpgsqlConnection db, string sql, NpgsqlTransaction? tx,
        params (string Name, object Value)[] parameters)
    {
        await using var command = Command(db, sql, tx, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    private static NpgsqlCommand Command(NpgsqlConnection db, string sql, NpgsqlTransaction? tx,
        (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, db, tx);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }
}
