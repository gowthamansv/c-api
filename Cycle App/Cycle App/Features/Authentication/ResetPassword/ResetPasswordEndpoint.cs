using Cycle_App.Data;
using CycleMaintenance.Services.Authentication;
using Dapper;
using FastEndpoints;
using Npgsql;

namespace CycleMaintenance.Features.Authentication.ResetPassword;

public class ResetPasswordEndpoint
    : Endpoint<ResetPasswordRequest, ResetPasswordResponse>
{
    private readonly IDbConnectionFactory _dbConnectionFactory;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ILogger<ResetPasswordEndpoint> _logger;

    public ResetPasswordEndpoint(
        IDbConnectionFactory dbConnectionFactory,
        IPasswordHasher passwordHasher,
        ILogger<ResetPasswordEndpoint> logger)
    {
        _dbConnectionFactory = dbConnectionFactory;
        _passwordHasher = passwordHasher;
        _logger = logger;
    }

    public override void Configure()
    {
        Post("/api/auth/reset-password/{token}");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting("PasswordResetPolicy"));
    }

    public override async Task HandleAsync(
        ResetPasswordRequest req,
        CancellationToken ct)
    {
        if (!PasswordResetTokenHelper.TryComputeTokenHash(req.Token, out var tokenHash))
        {
            AddError("Token", "Invalid password reset token.");
            await Send.ErrorsAsync(400, ct);
            return;
        }

        try
        {
            using var connection = _dbConnectionFactory.CreateConnection();
            if (connection is not NpgsqlConnection dbConnection)
            {
                throw new InvalidOperationException("Expected an Npgsql database connection.");
            }

            await dbConnection.OpenAsync(ct);
            await using var transaction = await dbConnection.BeginTransactionAsync(ct);

            try
            {
                // Lock the token row for the duration of the transaction to prevent concurrent reuse.
                const string findTokenSql = """
                    SELECT
                        Id,
                        UserId,
                        ExpiresAt,
                        UsedAt
                    FROM UserTokens
                    WHERE TokenHash = @TokenHash
                      AND TokenType = @TokenType
                    FOR UPDATE;
                    """;

                var tokenRecord = await dbConnection.QuerySingleOrDefaultAsync<ResetTokenRecord>(
                    findTokenSql,
                    new
                    {
                        TokenHash = tokenHash,
                        TokenType = PasswordResetTokenHelper.TokenType
                    },
                    transaction);

                if (tokenRecord is null)
                {
                    await transaction.RollbackAsync(ct);
                    AddError("Token", "Invalid password reset token.");
                    await Send.ErrorsAsync(400, ct);
                    return;
                }

                if (tokenRecord.UsedAt.HasValue)
                {
                    await transaction.RollbackAsync(ct);
                    AddError("Token", "This password reset token has already been used.");
                    await Send.ErrorsAsync(400, ct);
                    return;
                }

                var nowUtc = DateTime.UtcNow;
                if (tokenRecord.ExpiresAt <= nowUtc)
                {
                    await transaction.RollbackAsync(ct);
                    AddError("Token", "This password reset token has expired.");
                    await Send.ErrorsAsync(400, ct);
                    return;
                }

                var passwordHash = _passwordHasher.HashPassword(req.NewPassword);

                const string updateUserSql = """
                    UPDATE Users
                    SET
                        PasswordHash = @PasswordHash,
                        UpdatedAt = @NowUtc
                    WHERE Id = @UserId
                      AND IsActive = TRUE;
                    """;

                var usersUpdated = await dbConnection.ExecuteAsync(
                    updateUserSql,
                    new
                    {
                        PasswordHash = passwordHash,
                        NowUtc = nowUtc,
                        UserId = tokenRecord.UserId
                    },
                    transaction);

                if (usersUpdated != 1)
                {
                    await transaction.RollbackAsync(ct);
                    AddError("Token", "Invalid password reset token.");
                    await Send.ErrorsAsync(400, ct);
                    return;
                }

                const string consumeTokenSql = """
                    UPDATE UserTokens
                    SET UsedAt = @NowUtc
                    WHERE Id = @TokenId
                      AND UsedAt IS NULL;
                    """;

                var tokensUpdated = await dbConnection.ExecuteAsync(
                    consumeTokenSql,
                    new
                    {
                        NowUtc = nowUtc,
                        TokenId = tokenRecord.Id
                    },
                    transaction);

                if (tokensUpdated != 1)
                {
                    await transaction.RollbackAsync(ct);
                    AddError("Token", "This password reset token has already been used.");
                    await Send.ErrorsAsync(400, ct);
                    return;
                }

                await transaction.CommitAsync(ct);
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reset password.");
            AddError("Server", "An unexpected error occurred. Please try again later.");
            await Send.ErrorsAsync(500, ct);
            return;
        }

        await Send.OkAsync(
            new ResetPasswordResponse
            {
                Message = "Password has been reset successfully."
            },
            ct);
    }

    private sealed class ResetTokenRecord
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime? UsedAt { get; set; }
    }
}
