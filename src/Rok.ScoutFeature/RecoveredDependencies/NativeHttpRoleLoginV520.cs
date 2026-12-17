// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Rok.Persistence;

public sealed class NativeHttpRoleLoginV520(LocalSdkCredentialIssuer issuer, NativeRoleServer server, NativeQuestProfilesV520? profiles, ILogger<NativeHttpRoleLoginV520>? logger = null)
{
	public async Task<IResult> Select(HttpContext context)
	{
		context.Response.Headers.CacheControl = "no-store";
		if (!NativeSdkHttpAuthentication.TryValidate(context, issuer, out LocalSdkCredentials credential))
		{
			return Failure(401);
		}
		IQueryCollection q = context.Request.Query;
		if (!long.TryParse(NativeSdkHttpAuthentication.One(q["player_id"]), NumberStyles.None, CultureInfo.InvariantCulture, out var player) || player <= 1000000 || !int.TryParse(NativeSdkHttpAuthentication.One(q["server_id"]), NumberStyles.None, CultureInfo.InvariantCulture, out var kingdom) || kingdom != server.ServerId || !int.TryParse(NativeSdkHttpAuthentication.One(q["region_id"]), NumberStyles.None, CultureInfo.InvariantCulture, out var region) || region != server.Region)
		{
			return Failure(400);
		}
		if (profiles == null)
		{
			return Failure(503);
		}
		if (!issuer.IsCurrent(credential))
		{
			return Failure(401);
		}
		using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, credential.Revoked);
		try
		{
			OwnedRoleSelection selected = await profiles.SelectPlayable(credential, player - 1000000, cancel.Token);
			if (!issuer.IsCurrent(credential) || credential.Revoked.IsCancellationRequested)
			{
				return Failure(401);
			}
			if (Environment.GetEnvironmentVariable("ROK_NATIVE_AUTH_OBSERVE") == "1")
			{
				logger?.LogInformation("Native HTTP role selection: validated=true owned=true changed={Changed} revision={Revision}", selected.Changed, selected.Revision);
			}
			return Results.Json(new
			{
				success = true
			});
		}
		catch (UnauthorizedAccessException)
		{
			return Failure(403);
		}
		catch (InvalidOperationException)
		{
			return Failure(503);
		}
		catch (OperationCanceledException) when (credential.Revoked.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
		{
			return Failure(401);
		}
	}

	private static IResult Failure(int status)
	{
		return Results.Json(new
		{
			success = false
		}, (JsonSerializerOptions?)null, (string?)null, (int?)status);
	}
}
