using backend.main.application.security;
using backend.main.features.cache;
using backend.main.infrastructure.redis;

using FluentAssertions;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Moq;

using StackExchange.Redis;

namespace backend.tests.Unit.Application.Security;

public class DataProtectionConfigurationTests
{
    [Fact]
    public void AddAppDataProtection_ShouldUseAStableApplicationName_AndTheRedisKeyRing()
    {
        using var provider = BuildProvider(new FakeRedisList());

        provider.GetRequiredService<IOptions<DataProtectionOptions>>().Value.ApplicationDiscriminator
            .Should().Be(DataProtectionConfiguration.ApplicationName);
        provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository
            .Should().BeOfType<RedisXmlRepository>();
    }

    [Fact]
    public void AddAppDataProtection_ShouldLeaveTheDefaultRepository_WhenPersistenceIsOff()
    {
        var services = new ServiceCollection().AddAppDataProtection(persistKeysToRedis: false);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository.Should().BeNull();
    }

    [Fact]
    public void TokensProtectedByOneReplica_ShouldBeReadableByAnother_ThatSharesRedis()
    {
        var redis = new FakeRedisList();
        using var replicaA = BuildProvider(redis);
        using var replicaB = BuildProvider(redis);

        var protectedPayload = Protector(replicaA).Protect("csrf-token-payload");

        Protector(replicaB).Unprotect(protectedPayload).Should().Be("csrf-token-payload");
        redis.Items.Should().NotBeEmpty("the key ring must live in Redis, not in process memory or on disk");
    }

    [Fact]
    public void TokensProtectedBeforeARestart_ShouldBeReadableAfterIt()
    {
        var redis = new FakeRedisList();
        string protectedPayload;
        using (var beforeRestart = BuildProvider(redis))
        {
            protectedPayload = Protector(beforeRestart).Protect("survives-restart");
        }

        using var afterRestart = BuildProvider(redis);

        Protector(afterRestart).Unprotect(protectedPayload).Should().Be("survives-restart");
    }

    [Fact]
    public void Protect_ShouldFailClosed_WhenRedisHasNeverBeenReached()
    {
        var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(new RedisReconnectState(new NoOpCacheService()))
            .AddAppDataProtection();
        using var provider = services.BuildServiceProvider();

        var act = () => Protector(provider).Protect("payload");

        act.Should().Throw<Exception>()
            .Where(exception => Flatten(exception).Any(inner =>
                inner.Message.Contains("Redis is unavailable", StringComparison.Ordinal)));
    }

    [Fact]
    public void ResolveKeyRingDatabase_ShouldUseTheReconnectedConnection()
    {
        var database = new Mock<IDatabase>().Object;
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(mux => mux.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database);
        var state = new RedisReconnectState(new NoOpCacheService());
        using var provider = new ServiceCollection().AddSingleton(state).BuildServiceProvider();

        var unavailable = () => DataProtectionConfiguration.ResolveKeyRingDatabase(provider);
        unavailable.Should().Throw<InvalidOperationException>().WithMessage("*Redis is unavailable*");

        state.SwitchToRedis(new NoOpCacheService(), new RedisResource(multiplexer.Object));

        DataProtectionConfiguration.ResolveKeyRingDatabase(provider).Should().BeSameAs(database);
    }

    private static ServiceProvider BuildProvider(FakeRedisList redis)
    {
        var state = new RedisReconnectState(new NoOpCacheService());
        state.SwitchToRedis(new NoOpCacheService(), new RedisResource(redis.Multiplexer));

        return new ServiceCollection()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(state)
            .AddAppDataProtection()
            .BuildServiceProvider();
    }

    private static IDataProtector Protector(IServiceProvider provider) =>
        provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("tests");

    private static IEnumerable<Exception> Flatten(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            yield return current;
    }

    /// <summary>An in-memory stand-in for the one Redis list the key ring uses.</summary>
    private sealed class FakeRedisList
    {
        public List<RedisValue> Items { get; } = [];

        public IConnectionMultiplexer Multiplexer
        {
            get
            {
                var database = new Mock<IDatabase>();
                database
                    .Setup(db => db.ListRange(
                        DataProtectionConfiguration.RedisKey, It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CommandFlags>()))
                    .Returns(() => Items.ToArray());
                database
                    .Setup(db => db.ListRightPush(
                        DataProtectionConfiguration.RedisKey, It.IsAny<RedisValue>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
                    .Callback<RedisKey, RedisValue, When, CommandFlags>((_, value, _, _) => Items.Add(value))
                    .Returns(() => Items.Count);

                var multiplexer = new Mock<IConnectionMultiplexer>();
                multiplexer
                    .Setup(mux => mux.GetDatabase(It.IsAny<int>(), It.IsAny<object?>()))
                    .Returns(database.Object);
                return multiplexer.Object;
            }
        }
    }
}
