using System.Net;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using LapCatCounter.Leaderboard;
using LapCatCounter.Leaderboard.Server;

await LeaderboardApplication.Build(args).RunAsync();

namespace LapCatCounter.Leaderboard.Server
{
    public static class LeaderboardApplication
    {
        public static WebApplication Build(string[] args)
        {
            var builder=WebApplication.CreateBuilder(args);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Logging.AddFilter("Microsoft.AspNetCore",LogLevel.Warning);
            if(string.IsNullOrEmpty(builder.Configuration["urls"])) builder.WebHost.UseUrls("http://127.0.0.1:3669");
            builder.WebHost.ConfigureKestrel(options=>options.Limits.MaxRequestBodySize=4096);
            builder.Services.ConfigureHttpJsonOptions(options=>options.SerializerOptions.UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow);
            builder.Services.Configure<ForwardedHeadersOptions>(options=>
            {
                options.ForwardedHeaders=ForwardedHeaders.XForwardedFor|ForwardedHeaders.XForwardedProto;
                options.ForwardLimit=1;
                options.KnownIPNetworks.Clear(); options.KnownProxies.Clear();
                options.KnownProxies.Add(IPAddress.Loopback); options.KnownProxies.Add(IPAddress.IPv6Loopback);
                foreach(var text in builder.Configuration.GetSection("Leaderboard:TrustedProxies").Get<string[]>() ?? [])
                    options.KnownProxies.Add(IPAddress.Parse(text));
            });
            builder.Services.AddRateLimiter(options=>
            {
                options.RejectionStatusCode=429;
                options.GlobalLimiter=PartitionedRateLimiter.Create<HttpContext,string>(context=>
                {
                    var sensitive=context.Request.Path.StartsWithSegments("/api/v1/register")||context.Request.Path.StartsWithSegments("/api/v1/recover");
                    var partition=(context.Connection.RemoteIpAddress?.ToString() ?? "unknown")+(sensitive?":account":":general");
                    return RateLimitPartition.GetFixedWindowLimiter(partition,_=>new FixedWindowRateLimiterOptions
                    { PermitLimit=sensitive?Math.Clamp(builder.Configuration.GetValue("Leaderboard:AccountRequestsPerMinute",12),1,600):Math.Clamp(builder.Configuration.GetValue("Leaderboard:RequestsPerMinute",120),1,6000), Window=TimeSpan.FromMinutes(1), QueueLimit=0, AutoReplenishment=true });
                });
                options.OnRejected=async (context,cancellation)=>
                {
                    context.HttpContext.Response.Headers.RetryAfter="60";
                    await context.HttpContext.Response.WriteAsJsonAsync(new ApiError("rate-limited"),cancellation);
                };
            });
            var path=builder.Configuration["Leaderboard:DatabasePath"] ?? "data/leaderboard.sqlite3";
            builder.Services.AddSingleton(new LeaderboardDatabase(Path.GetFullPath(path,builder.Environment.ContentRootPath)));
            var app=builder.Build();
            app.UseForwardedHeaders();
            app.Use(async (context,next)=>
            {
                context.Response.Headers.CacheControl="no-store";
                context.Response.Headers.XContentTypeOptions="nosniff";
                var development=app.Environment.IsDevelopment()||app.Environment.IsEnvironment("Testing");
                var allowLoopback=development&&app.Configuration.GetValue<bool>("Leaderboard:AllowInsecureLoopback")&&
                    context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address);
                if(!context.Request.IsHttps&&!allowLoopback)
                { context.Response.StatusCode=400; await context.Response.WriteAsJsonAsync(new ApiError("https-required")); return; }
                try { await next(context); }
                catch(SqliteException ex) when(ex.SqliteErrorCode is 5 or 6)
                { context.Response.StatusCode=503; context.Response.Headers.RetryAfter="300"; await context.Response.WriteAsJsonAsync(new ApiError("temporarily-unavailable")); }
                catch(BadHttpRequestException ex)
                { context.Response.StatusCode=ex.StatusCode; await context.Response.WriteAsJsonAsync(new ApiError("invalid-request")); }
                catch(Exception)
                { context.Response.StatusCode=500; await context.Response.WriteAsJsonAsync(new ApiError("server-error")); }
            });
            app.UseRateLimiter();
            app.MapGet("/",()=>Results.Text("Lap Cat Counter leaderboard service. Enable the optional leaderboard in the plugin's Settings."));
            app.MapGet("/api/v1/info",()=>new ServiceInfo(1,"Public usernames and self-reported lap times only. No personal lap history backups."));
            app.MapPost("/api/v1/register",(HttpContext context,RegisterRequest request,LeaderboardDatabase database)=>
            {
                var code=Credential(context);
                if(code is null) return Results.Unauthorized();
                var name=request.Username?.Trim();
                if(!LeaderboardProtocol.ValidName(name)) return Results.BadRequest(new ApiError("invalid-username"));
                var profile=database.Register(name!,code);
                return profile is null?Results.Conflict(new ApiError("username-unavailable")):Results.Ok(profile);
            });
            app.MapPost("/api/v1/recover",(HttpContext context,LeaderboardDatabase database)=>
            {
                var code=Credential(context);
                return code is not null&&database.Recover(code) is { } profile?Results.Ok(profile):Results.Unauthorized();
            });
            app.MapGet("/api/v1/leaderboard",(HttpContext context,LeaderboardDatabase database)=>
            {
                var board=context.Request.Query["board"].FirstOrDefault() ?? "total";
                if(!LeaderboardProtocol.ValidBoard(board)) return Results.BadRequest(new ApiError("invalid-board"));
                ProfileReply? profile=null;
                if(context.Request.Headers.ContainsKey("Authorization"))
                {
                    var code=Credential(context); profile=code is null?null:database.Recover(code);
                    if(profile is null) return Results.Unauthorized();
                }
                return Results.Ok(database.Board(board,profile));
            });
            app.MapPut("/api/v1/totals",(HttpContext context,LeaderboardTotals totals,LeaderboardDatabase database)=>
            {
                var board=context.Request.Query["board"].FirstOrDefault() ?? "total";
                if(!LeaderboardProtocol.ValidBoard(board)||!totals.IsValid) return Results.BadRequest(new ApiError("invalid-totals"));
                var code=Credential(context);
                if(code is null||!database.Update(code,totals)) return Results.Unauthorized();
                return Results.Ok(database.Board(board,database.Recover(code)));
            });
            app.MapDelete("/api/v1/profile",(HttpContext context,LeaderboardDatabase database)=>
            { var code=Credential(context); return code is not null&&database.Delete(code)?Results.NoContent():Results.Unauthorized(); });
            return app;
        }
        private static string? Credential(HttpContext context)
        {
            var value=context.Request.Headers.Authorization.ToString();
            var code=value.StartsWith("Bearer ",StringComparison.Ordinal)?value[7..]:null;
            return LeaderboardProtocol.ValidCode(code)?code:null;
        }
    }
}
