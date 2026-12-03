using backend.main.features.profile.contracts;

namespace backend.main.features.clubs.discussions
{
    public interface IClubDiscussionService
    {
        /// <summary>
        /// Starts a discussion in a club. The caller must be a member of the club (or owner/staff/admin),
        /// regardless of whether the club is public or private.
        /// </summary>
        Task<ClubDiscussion> CreateAsync(int clubId, int userId, string? userRole, string title, string description);

        /// <summary>
        /// Lists a club's discussions newest-first, together with the author records needed to render them.
        /// Readable anonymously for public clubs; private clubs require membership or staff access.
        /// </summary>
        Task<(IReadOnlyList<ClubDiscussion> Discussions, IReadOnlyDictionary<int, UserListRecord> Authors, int TotalCount)>
            GetByClubIdAsync(int clubId, int? requestingUserId, string? requestingUserRole, int page, int pageSize);

        /// <summary>
        /// Updates a discussion. Only the original author may do so, while they can still take part
        /// in the club (<c>club.participate</c>).
        /// </summary>
        Task<ClubDiscussion> UpdateAsync(
            int clubId, int discussionId, int userId, string? userRole, string title, string description);

        /// <summary>
        /// Deletes a discussion: its author while they can still take part in the club, staff who
        /// outrank the author, or an admin. Removing someone else's discussion needs a reason and is
        /// logged. Answers not found when it was already deleted.
        /// </summary>
        Task DeleteAsync(int clubId, int discussionId, int userId, string? userRole, string? reason = null);
    }
}
