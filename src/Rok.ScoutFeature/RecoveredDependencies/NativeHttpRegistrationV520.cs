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
using Rok.CharacterCreation;

public sealed class NativeHttpRegistrationV520(LocalSdkCredentialIssuer issuer, NativeRoleServer server, NativeQuestProfilesV520? profiles, ILogger<NativeHttpRegistrationV520>? logger = null)
{
	public async Task<IResult> Register(HttpContext context)
	{
		context.Response.Headers.CacheControl = "no-store";
		if (!NativeSdkHttpAuthentication.TryValidate(context, issuer, out LocalSdkCredentials credential))
		{
			return Failure(401);
		}
		IQueryCollection q = context.Request.Query;
		if (!int.TryParse(NativeSdkHttpAuthentication.One(q["server_id"]), NumberStyles.None, CultureInfo.InvariantCulture, out var kingdom) || kingdom != server.ServerId || !int.TryParse(NativeSdkHttpAuthentication.One(q["region_id"]), NumberStyles.None, CultureInfo.InvariantCulture, out var region) || region != server.Region)
		{
			return Failure(400);
		}
		string[] array = new string[2] { "fun_battle_ori_server_id", "does_reflow" };
		foreach (string key in array)
		{
			if (q.ContainsKey(key) && NativeSdkHttpAuthentication.One(q[key]) != "0")
			{
				return Failure(400);
			}
		}
		if (profiles == null || !profiles.RegistrationEnabled)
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
			PendingRegistration pending = await profiles.RegisterPending(credential, cancel.Token);
			if (!issuer.IsCurrent(credential) || credential.Revoked.IsCancellationRequested)
			{
				return Failure(401);
			}
			if (Environment.GetEnvironmentVariable("ROK_NATIVE_AUTH_OBSERVE") == "1")
			{
				logger?.LogInformation("Native HTTP pending registration: validated=true owned=true created={Created} selectedChanged={Changed} revision={Revision} cityInitialized=false", pending.Created, pending.SelectionChanged, pending.SelectionRevision);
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
		catch (CharacterLimitException)
		{
			return Failure(409);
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
