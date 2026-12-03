using backend.main.features.clubs;
using backend.main.features.clubs.discussions;
using backend.main.features.clubs.discussions.replies;
using backend.main.features.clubs.posts;
using backend.main.features.clubs.posts.comments;
using backend.main.features.profile;
using backend.main.infrastructure.database.core;

using FluentAssertions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace backend.tests.Unit.Features.Clubs;

/// <summary>
/// A soft delete claims the row with one conditional update, so only the call that actually
/// deletes an item runs its callback. Moderation staging relies on this to log a removal once.
/// </summary>
public class SoftDeleteClaimTests
{
    private const int ClubId = 7;
    private const int UserId = 11;

    [Fact]
    public async Task CommentSoftDelete_ShouldRunTheCallbackOnlyForTheCallThatDeletes()
    {
        await using var harness = await Harness.CreateAsync();
        var repository = new PostCommentRepository(harness.Db);
        var calls = 0;

        var first = await repository.SoftDeleteAsync(harness.CommentId, () => calls++);
        var second = await repository.SoftDeleteAsync(harness.CommentId, () => calls++);

        calls.Should().Be(1);
        first!.IsDeleted.Should().BeTrue();
        first.Content.Should().BeEmpty();
        second!.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task ReplySoftDelete_ShouldRunTheCallbackOnlyForTheCallThatDeletes()
    {
        await using var harness = await Harness.CreateAsync();
        var repository = new ClubDiscussionReplyRepository(harness.Db);
        var calls = 0;

        var first = await repository.SoftDeleteAsync(harness.ReplyId, () => calls++);
        var second = await repository.SoftDeleteAsync(harness.ReplyId, () => calls++);

        calls.Should().Be(1);
        first!.IsDeleted.Should().BeTrue();
        second!.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task SoftDelete_ShouldReturnNull_WhenTheItemDoesNotExist()
    {
        await using var harness = await Harness.CreateAsync();
        var calls = 0;

        (await new PostCommentRepository(harness.Db).SoftDeleteAsync(999, () => calls++)).Should().BeNull();
        (await new ClubDiscussionReplyRepository(harness.Db).SoftDeleteAsync(999, () => calls++)).Should().BeNull();
        calls.Should().Be(0);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        public AppDatabaseContext Db { get; }
        public int CommentId { get; private set; }
        public int ReplyId { get; private set; }

        private Harness(SqliteConnection connection, AppDatabaseContext db)
        {
            _connection = connection;
            Db = db;
        }

        public static async Task<Harness> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new AppDatabaseContext(new DbContextOptionsBuilder<AppDatabaseContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();

            db.Users.Add(new User { Id = UserId, Email = "member@test.local", Usertype = "Participant" });
            db.Clubs.Add(new Club
            {
                Id = ClubId,
                UserId = UserId,
                Name = "Claim Club",
                Description = "A club used for soft delete tests.",
                Clubtype = ClubType.Gaming,
                ClubImage = "https://cdn.test/clubs/claim.png"
            });
            var post = new ClubPost { ClubId = ClubId, UserId = UserId, Title = "Post", Content = "Body" };
            var discussion = new ClubDiscussion { ClubId = ClubId, UserId = UserId, Title = "Topic", Description = "Body" };
            db.ClubPosts.Add(post);
            db.ClubDiscussions.Add(discussion);
            await db.SaveChangesAsync();

            var comment = new PostComment { PostId = post.Id, UserId = UserId, Content = "Spam" };
            var reply = new ClubDiscussionReply { DiscussionId = discussion.Id, UserId = UserId, Content = "Spam" };
            db.PostComments.Add(comment);
            db.ClubDiscussionReplies.Add(reply);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            return new Harness(connection, db) { CommentId = comment.Id, ReplyId = reply.Id };
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
