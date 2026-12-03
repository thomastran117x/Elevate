using Microsoft.EntityFrameworkCore;

namespace backend.main.infrastructure.database.core;

public static class DatabaseTransactions
{
    /// <summary>
    /// Runs a unit of work in a transaction through the context's execution strategy and returns
    /// its result.
    /// </summary>
    /// <remarks>
    /// The context enables retry-on-failure, and that strategy refuses a user-initiated
    /// transaction unless the whole unit runs through it. A transient failure re-runs
    /// <paramref name="action"/> from the start, so it must be safe to repeat: build entities
    /// inside it, or stage the same instance again, rather than adding new ones on each attempt.
    /// </remarks>
    public static async Task<T> ExecuteInTransactionAsync<T>(this DbContext db, Func<Task<T>> action)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            try
            {
                var result = await action();
                await transaction.CommitAsync();
                return result;
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        });
    }

    /// <inheritdoc cref="ExecuteInTransactionAsync{T}(DbContext, Func{Task{T}})"/>
    public static Task ExecuteInTransactionAsync(this DbContext db, Func<Task> action) =>
        db.ExecuteInTransactionAsync(async () =>
        {
            await action();
            return true;
        });
}
