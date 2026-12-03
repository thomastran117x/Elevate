namespace backend.main.features.clubs.posts.comments;

public interface IPostCommentRepository
{
    Task<PostComment> CreateAsync(PostComment comment);
    Task<PostComment?> GetByIdAsync(int id);
    Task<(List<PostComment> Items, bool HasMore)> GetPageAsync(
        int postId, int? parentCommentId, PostCommentSort sort,
        PostCommentCursor? cursor, int pageSize);
    Task<int> CountByParentAsync(int postId, int? parentCommentId);
    Task<Dictionary<int, int>> CountByPostIdsAsync(IEnumerable<int> postIds);
    Task<Dictionary<int, int>> GetDirectReplyCountsAsync(IEnumerable<int> commentIds);
    Task<Dictionary<int, PostCommentReactionSummary>> GetReactionSummariesAsync(
        IEnumerable<int> commentIds, int? currentUserId);
    Task<PostComment?> UpdateAsync(int id, string content);
    /// <summary>
    /// Soft-deletes the item. <paramref name="onDeleted"/> runs inside the deleting transaction,
    /// before its save, only when this call is the one that deleted it; an item already deleted,
    /// or deleted concurrently by another request, is returned without running it.
    /// </summary>
    Task<PostComment?> SoftDeleteAsync(int id, Action? onDeleted = null);
    Task<PostCommentReactionSummary> SetReactionAsync(
        int commentId, int userId, PostCommentReactionType reaction);
    Task<PostCommentReactionSummary> ClearReactionAsync(int commentId, int userId);
}
