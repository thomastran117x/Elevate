using backend.main.features.cache;

namespace backend.main.infrastructure.redis
{
    /// <summary>
    /// Holds the current cache implementation (NoOp or Redis), and the Redis connection once
    /// there is one. When Redis reconnects, the background service switches both.
    /// </summary>
    public sealed class RedisReconnectState
    {
        private volatile ICacheService _current;
        private volatile RedisResource? _resource;

        public RedisReconnectState(ICacheService initial)
        {
            _current = initial;
        }

        public ICacheService Current => _current;

        /// <summary>The live Redis connection, or null while Redis has never been reached.</summary>
        public RedisResource? Resource => _resource;

        /// <summary>
        /// Switches to the Redis-backed cache after a successful reconnection.
        /// Thread-safe.
        /// </summary>
        public void SwitchToRedis(ICacheService redisCache, RedisResource? resource = null)
        {
            if (resource is not null)
                _resource = resource;

            Interlocked.Exchange(ref _current, redisCache);
        }
    }
}
