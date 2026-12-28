using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace MatBu.Api;

/// <summary>
/// Repositories between a Primary and its Secondaries (<c>/api/secondary/repository/v1</c> on the Primary, called with the token of a Secondary). <c>sessions/*</c>: a
/// Secondary uses a repository the Primary has opened for it. <c>next</c> and <c>calls/*</c>: a Secondary that has a repository fetches what the Primary wants from it.
/// </summary>
public static class RepositoryApi
{
    // One MiB more than the largest body, so that what is too long is answered with an explanation and not with a broken line.
    private static readonly RequestSizeLimitAttribute BodyLimit = new(RepositoryWire.MaximumBodyLength + 1024L * 1024);

    public static void MapRepositoryApi(this IEndpointRouteBuilder app)
    {
        // From here on no Secondary can answer any more: nobody may wait for one, or stopping MatBu would take longer than Docker allows.
        var relay = app.ServiceProvider.GetRequiredService<RepositoryRelay>();
        app.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(relay.Dispose);
        var api = app.MapGroup("/api/secondary/repository/v1");
        api.MapGet("/sessions/{sessionId}", DescribeAsync);
        api.MapPost("/sessions/{sessionId}/{operation}", InvokeAsync).WithMetadata(BodyLimit);
        api.MapPost("/next", NextAsync);
        api.MapPost("/calls/{callId}", AnswerAsync).WithMetadata(BodyLimit);
        api.MapPost("/calls/{callId}/alive", Alive);
    }

    // ---- A Secondary uses a repository --------------------------------------------------------------------------------------------

    private static Task DescribeAsync(HttpContext context, string sessionId, RepositorySessionRegistry registry, PersistentStore store, IHostApplicationLifetime lifetime) =>
        Authenticate(context, store) is { } instance ? DescribeForAsync(context, instance.Id, sessionId, registry, lifetime) : Task.CompletedTask;

    /// <param name="key">To whom the session has to belong: the id of a Secondary, or the key of a computer (<see cref="Services.Desktop.DesktopRules.SessionKeyOf"/>).</param>
    internal static Task DescribeForAsync(HttpContext context, long key, string sessionId, RepositorySessionRegistry registry, IHostApplicationLifetime lifetime) =>
        WithSessionAsync(context, key, sessionId, registry, lifetime, (session, guard) => WriteAsync(context, isError: false, RepositoryJson.ToBytes(session.Info), guard));

    private static Task InvokeAsync(HttpContext context, string sessionId, string operation, RepositorySessionRegistry registry, PersistentStore store, LineLimits limits, IHostApplicationLifetime lifetime) =>
        Authenticate(context, store) is { } instance ? InvokeForAsync(context, instance.Id, sessionId, operation, registry, lifetime, limits) : Task.CompletedTask;

    /// <inheritdoc cref="DescribeForAsync(HttpContext, long, string, RepositorySessionRegistry, IHostApplicationLifetime)"/>
    /// <param name="limits">Null for a computer: only the line of a site has a limit.</param>
    internal static Task InvokeForAsync(HttpContext context, long key, string sessionId, string operation, RepositorySessionRegistry registry, IHostApplicationLifetime lifetime, LineLimits? limits = null) =>
        WithSessionAsync(context, key, sessionId, registry, lifetime, async (session, guard) =>
        {
            if (!Guid.TryParse(context.Request.Headers[RepositoryHeaders.Request].FirstOrDefault(), out var requestId))
            {
                Refuse(context, StatusCodes.Status400BadRequest, RepositoryHeaders.Error);
                return;
            }
            if (operation == RepositoryWire.Close)
            {
                await registry.ReleaseAsync(session.Id);
                await WriteAsync(context, isError: false, default, guard);
                return;
            }
            var input = limits?.Receive(key, context.Request.Body, registry.Options);
            var (state, known, answer) = await session.InvokeAsync(requestId, operation, context.Request.Headers.ContainsKey(RepositoryHeaders.Repeat), context.Request.ContentLength, async token =>
            {
                // From here on the bytes have to move; the time the request waited for memory does not count.
                guard.Moved();
                return await ReceiveAsync(context, input ?? context.Request.Body, guard.Moved, token);
            }, guard.Token, input is null ? null : input.SettleAsync, isSlow: limits?.Line(key, LineDirection.FromSite).IsLimited == true);
            guard.Moved();
            switch (state)
            {
                case OperationState.Finished:
                    await WriteAsync(context, answer.IsError, answer.Body, guard, output: limits?.Send(key, context.Response.Body, registry.Options, isAnswer: true));
                    if (known is not null) session.Delivered(known);
                    break;
                case OperationState.Pending:
                    Refuse(context, StatusCodes.Status202Accepted, RepositoryHeaders.Pending);
                    await context.Response.WriteAsJsonAsync(new { pending = true }, guard.Token);
                    break;
                case OperationState.Unknown:
                    Refuse(context, StatusCodes.Status409Conflict, RepositoryHeaders.Unknown);
                    break;
                default:
                    Busy(context);
                    break;
            }
        });

    private static async Task WithSessionAsync(HttpContext context, long key, string sessionId, RepositorySessionRegistry registry, IHostApplicationLifetime lifetime, Func<RegisteredSession, StallGuard, Task> action)
    {
        if (registry.Find(sessionId) is not { } session)
        {
            Refuse(context, StatusCodes.Status404NotFound, RepositoryHeaders.Lost);
            return;
        }
        if (session.InstanceId != key)
        {
            Refuse(context, StatusCodes.Status403Forbidden, RepositoryHeaders.Error);
            return;
        }
        session.Enter();
        try { await GuardAsync(context, registry.Options, lifetime, guard => action(session, guard)); }
        finally { session.Leave(); }
    }

    // ---- A Secondary has a repository ----------------------------------------------------------------------------------------------

    private static async Task NextAsync(HttpContext context, RepositoryRelay relay, PersistentStore store, LineLimits limits, IHostApplicationLifetime lifetime)
    {
        if (Authenticate(context, store) is not { } instance) return;
        var host = context.Request.Headers[RepositoryHeaders.Host].FirstOrDefault() ?? "";
        context.Response.Headers[RepositoryHeaders.Primary] = relay.StartId;
        await GuardAsync(context, relay.Options, lifetime, async guard =>
        {
            var call = await relay.NextAsync(instance.Id, host, guard.Token);
            if (call is null)
            {
                Refuse(context, StatusCodes.Status204NoContent, RepositoryHeaders.Ok);
                return;
            }
            var isDelivered = false;
            try
            {
                guard.Moved();
                context.Response.Headers[RepositoryHeaders.Call] = call.Id;
                context.Response.Headers[RepositoryHeaders.Session] = call.Session.Id;
                context.Response.Headers[RepositoryHeaders.Operation] = call.Operation;
                await WriteAsync(context, isError: false, call.Body, guard, () => relay.Delivering(call), limits.Send(instance.Id, context.Response.Body, relay.Options, isAnswer: false));
                isDelivered = true;
            }
            finally
            {
                if (!isDelivered) relay.DeliveryFailed(call);
            }
        });
    }

    private static async Task AnswerAsync(HttpContext context, string callId, RepositoryRelay relay, PersistentStore store, LineLimits limits, IHostApplicationLifetime lifetime)
    {
        var host = context.Request.Headers[RepositoryHeaders.Host].FirstOrDefault() ?? "";
        if (FindCall(context, callId, host, relay, store) is not { } call) return;
        await GuardAsync(context, relay.Options, lifetime, async guard =>
        {
            relay.Touch(call, host);
            var input = limits.Receive(call.Session.InstanceId, context.Request.Body, relay.Options);
            var room = await relay.AnswersFrom(call.Session.InstanceId).TryReserveAsync(context.Request.ContentLength ?? RepositoryWire.MaximumBodyLength, relay.Options.AnswerWithin, guard.Token);
            if (room is null)
            {
                Busy(context);
                return;
            }
            try
            {
                guard.Moved();
                var body = await ReceiveAsync(context, input, () =>
                {
                    guard.Moved();
                    relay.Touch(call);
                }, guard.Token);
                if (!relay.Answer(call, host, context.Request.Headers[RepositoryHeaders.Status].FirstOrDefault() == RepositoryHeaders.Error, body, room, input.SettleAsync))
                {
                    NotWaiting(context, callId, call.Session.InstanceId, host, relay);
                    return;
                }
                // It belongs to the one who waits for the answer now.
                room = null;
                await WriteAsync(context, isError: false, default, guard);
            }
            finally { room?.Dispose(); }
        });
    }

    private static void Alive(HttpContext context, string callId, RepositoryRelay relay, PersistentStore store)
    {
        var host = context.Request.Headers[RepositoryHeaders.Host].FirstOrDefault() ?? "";
        if (FindCall(context, callId, host, relay, store) is not { } call) return;
        relay.Touch(call, host);
        Refuse(context, StatusCodes.Status200OK, RepositoryHeaders.Ok);
    }

    private static RelayCall? FindCall(HttpContext context, string callId, string host, RepositoryRelay relay, PersistentStore store)
    {
        if (Authenticate(context, store) is not { } instance) return null;
        var call = relay.Find(callId);
        if (call is null) NotWaiting(context, callId, instance.Id, host, relay);
        else if (call.Session.InstanceId != instance.Id)
        {
            Refuse(context, StatusCodes.Status403Forbidden, RepositoryHeaders.Error);
            return null;
        }
        return call;
    }

    /// <summary>Nobody waits for this answer (any more), except when it has already arrived and only the Secondary does not know that.</summary>
    private static void NotWaiting(HttpContext context, string callId, long instanceId, string host, RepositoryRelay relay)
    {
        if (relay.HasOpened(callId, instanceId, host)) Refuse(context, StatusCodes.Status200OK, RepositoryHeaders.Ok);
        else Refuse(context, StatusCodes.Status410Gone, RepositoryHeaders.Lost);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------------------

    /// <summary>The gate in Program.cs also lets a signed-in person through; only a Secondary may come here.</summary>
    private static MatBuInstance? Authenticate(HttpContext context, PersistentStore store)
    {
        var instance = store.FindSecondary(context.Request.Headers[RepositoryHeaders.Token].FirstOrDefault());
        if (instance is null) Refuse(context, StatusCodes.Status401Unauthorized, RepositoryHeaders.Error);
        return instance;
    }

    /// <summary>
    /// A slow line may take its time, one that is dead may not: the lower limits of Kestrel (240 bytes a second) are switched off, and a request ends when
    /// nothing has moved for a while. A MatBu that is being stopped does not wait for held requests; the Secondary asks again.
    /// </summary>
    private static async Task GuardAsync(HttpContext context, RepositoryConnectionOptions options, IHostApplicationLifetime lifetime, Func<StallGuard, Task> action)
    {
        if (context.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } request) request.MinDataRate = null;
        if (context.Features.Get<IHttpMinResponseDataRateFeature>() is { } response) response.MinDataRate = null;
        using var guard = new StallGuard(options.StallTimeout, context.RequestAborted, lifetime.ApplicationStopping);
        try { await action(guard); }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or InvalidDataException)
        {
            // Too late for an answer: only a broken line tells the other side that this one is incomplete.
            if (context.RequestAborted.IsCancellationRequested || context.Response.HasStarted) context.Abort();
            else if (exception is InvalidDataException || exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }) Refuse(context, StatusCodes.Status413PayloadTooLarge, RepositoryHeaders.Error);
            else Busy(context);
        }
    }

    /// <summary>
    /// A cancelled read leaves the body in the middle. Nothing can follow it on this connection, and Kestrel would report its own attempt to skip the rest as an error.
    /// </summary>
    private static async Task<byte[]> ReceiveAsync(HttpContext context, Stream input, Action moved, CancellationToken cancellationToken)
    {
        try { return await RepositoryWire.ReceiveAsync(input, context.Request.ContentLength, moved, cancellationToken); }
        catch (OperationCanceledException)
        {
            context.Abort();
            throw;
        }
    }

    internal static void Refuse(HttpContext context, int statusCode, string state)
    {
        context.Response.StatusCode = statusCode;
        context.Response.Headers[RepositoryHeaders.Status] = state;
    }

    private static void Busy(HttpContext context)
    {
        Refuse(context, StatusCodes.Status503ServiceUnavailable, RepositoryHeaders.Busy);
        context.Response.Headers.RetryAfter = "5";
    }

    private static async Task WriteAsync(HttpContext context, bool isError, ReadOnlyMemory<byte> body, StallGuard guard, Action? moved = null, Stream? output = null)
    {
        Refuse(context, StatusCodes.Status200OK, isError ? RepositoryHeaders.Error : RepositoryHeaders.Ok);
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = body.Length;
        await RepositoryWire.SendAsync(output ?? context.Response.Body, body, () =>
        {
            guard.Moved();
            moved?.Invoke();
        }, guard.Token);
        await context.Response.CompleteAsync();
    }
}
