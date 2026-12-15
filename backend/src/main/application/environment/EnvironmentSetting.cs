using backend.main.application.security;
using backend.main.shared.utilities.logger;
using backend.main.utilities;


namespace backend.main.application.environment
{
    public static class EnvironmentSetting
    {
        private static readonly bool _runningInContainer;
        private static readonly string _dbConnectionString;
        private static readonly string _redisConnection;
        private static readonly string _jwtSecretKeyAccess;
        private static readonly IReadOnlyList<string> _jwtSecretKeyAccessPrevious;
        private static readonly string _jwtSecretKeyVerification;
        private static readonly string? _googleCaptchaSecret;
        private static readonly string[] _corsWhiteList;
        private static readonly string? _email;
        private static readonly string? _password;
        private static readonly string? _smtpServer;
        private static readonly int _smtpPort;
        private static readonly string _frontendBaseUrl;
        private static readonly string? _microsoftClientId;
        private static readonly string? _microsoftTenantId;
        private static readonly string? _googleClientId;
        private static readonly string? _googleClientSecret;
        private static readonly string? _appleClientId;
        private static readonly string? _paypalClientId;
        private static readonly string? _paypalSecretId;
        private static readonly string? _paypalApi;
        private static readonly string? _azureStorageConnectionString;
        private static readonly string? _azureStorageContainerName;
        private static readonly string _azureStorageQuarantineContainerName;
        private static readonly string? _elasticsearchUrl;
        private static readonly string _kafkaBootstrapServers;
        private static readonly string _clubIndexTopic;
        private static readonly string _clubIndexGroupId;
        private static readonly string _clubIndexDlqTopic;
        private static readonly string _clubPostIndexTopic;
        private static readonly string _clubPostIndexGroupId;
        private static readonly string _clubPostIndexDlqTopic;
        private static readonly string _eventIndexTopic;
        private static readonly string _eventIndexGroupId;
        private static readonly string _eventIndexDlqTopic;
        private static readonly string _emailTopic;
        private static readonly string _emailGroupId;
        private static readonly string _emailDlqTopic;
        private static readonly string _smsTopic;
        private static readonly string _smsGroupId;
        private static readonly string _smsDlqTopic;
        private static readonly string _emailStatusTopic;
        private static readonly string _emailStatusGroupId;
        private static readonly string _mediaValidationTopic;
        private static readonly string _mediaValidationGroupId;
        private static readonly string _mediaValidationDlqTopic;
        private static readonly string _mediaValidationStatusTopic;
        private static readonly string _mediaValidationStatusGroupId;
        private static readonly string _securityHistoryTopic;
        private static readonly string _securityHistoryGroupId;
        private static readonly string _securityHistoryDlqTopic;
        private static readonly string? _twilioAccountSid;
        private static readonly string? _twilioAuthToken;
        private static readonly string? _twilioMessagingServiceSid;
        private static readonly string? _twilioFromPhoneNumber;
        private static readonly bool _authSmsMfaEnrollmentEnabled;
        private static readonly string _totpEncryptionKey;
        private static readonly IReadOnlyList<string> _totpEncryptionKeysPrevious;
        private static readonly string _appEnvironment;
        private static readonly string _logLevel;
        private static readonly HashSet<string> _configuredRequiredKeys = new(StringComparer.Ordinal);
        private const string DefaultJwtSecretAccess = "unit_test_secret_12345678901234567890";
        private const string DefaultJwtSecretVerification =
            "unit_test_verification_secret_12345678901234567890";
        private const string DefaultTotpEncryptionKey = "dW5pdF90ZXN0X3RvdHBfZW5jcnlwdGlvbl9rZXkxMjM=";
        private const string PlaceholderSecretPrefix = "change_me";

        // Every secret value that has been published in this repository: the in-code
        // defaults above, Compose fallbacks, .env.example, bin/env.ps1, and the
        // Kubernetes manifest. Anyone can read these, so production refuses them.
        private static readonly HashSet<string> PublishedSecrets = new(StringComparer.Ordinal)
        {
            DefaultJwtSecretAccess,
            DefaultJwtSecretVerification,
            DefaultTotpEncryptionKey,
            "amazing_secret_key_yup_yes_abcdef123",
            "amazing_verification_secret_yup_yes_abcdef123",
            "change_me_access_secret_12345678901234567890",
            "change_me_verification_secret_12345678901234567890",
            "change_me_dev_secret",
        };

        static EnvironmentSetting()
        {
            _runningInContainer = IsRunningInContainer();
            TryLoadEnvFile();

            _dbConnectionString = GetRequiredOrDefault(
                "DB_CONNECTION_STRING",
                ["DB_CONNECTION_STRING"],
                "Host=localhost;Port=5432;Database=database;Username=postgres;Password=password123"
            );

            _redisConnection = GetRequiredOrDefault(
                "REDIS_URL",
                ["REDIS_URL", "REDIS_CONNECTION"],
                "localhost:6379"
            );

            _jwtSecretKeyAccess = GetRequiredOrDefault(
                "JWT_SECRET_ACCESS",
                ["JWT_SECRET_ACCESS", "JWT_SECRET_KEY"],
                DefaultJwtSecretAccess
            );

            // Validation-only keys from an overlapping rotation; see JwtSigningKeyRing.
            _jwtSecretKeyAccessPrevious = ParseList(GetOptional(["JWT_SECRET_ACCESS_PREVIOUS"]));

            _jwtSecretKeyVerification = GetRequiredOrDefault(
                "JWT_SECRET_VERIFICATION",
                ["JWT_SECRET_VERIFICATION"],
                DefaultJwtSecretVerification
            );

            _googleCaptchaSecret = GetOptional(["GOOGLE_CAPTCHA_SECRET"]);

            _email = GetOptional(["EMAIL_USER"]);
            _password = GetOptional(["EMAIL_PASSWORD"]);
            _smtpServer = GetOptional(["SMTP_SERVER"]);
            _smtpPort = GetOptional(["SMTP_PORT"]) is string smtpPortText
                && int.TryParse(smtpPortText, out var smtpPort)
                ? smtpPort
                : 587;
            _frontendBaseUrl = GetOrDefault(
                ["Frontend:BaseUrl", "FRONTEND_URL"],
                "http://localhost:3090"
            );

            _microsoftClientId = GetOptional(["MS_CLIENT_ID"]);
            _microsoftTenantId = GetOptional(["MS_TENANT_ID"]);
            _googleClientId = GetOptional(["GOOGLE_CLIENT_ID"]);
            _googleClientSecret = GetOptional(["GOOGLE_CLIENT_SECRET"]);
            _appleClientId = GetOptional(["APPLE_CLIENT_ID"]);

            _azureStorageConnectionString = GetOptional(["AZURE_STORAGE_CONNECTION_STRING"]);
            _azureStorageContainerName = GetOptional(["AZURE_STORAGE_CONTAINER_NAME"]);
            // Private: presigned uploads land here and are only copied to the public container
            // once validated. Same storage account and connection string as the public one.
            _azureStorageQuarantineContainerName = GetOrDefault(
                ["AZURE_STORAGE_QUARANTINE_CONTAINER_NAME"],
                "event-assets-quarantine");

            _elasticsearchUrl = GetOptional(["ELASTICSEARCH_URL"]);
            _kafkaBootstrapServers = GetOrDefault(
                ["KAFKA_BOOTSTRAP_SERVERS"],
                "localhost:9092"
            );
            _clubIndexTopic = GetOrDefault(
                ["CLUB_INDEX_TOPIC"],
                "club-index-events"
            );
            _clubIndexGroupId = GetOrDefault(
                ["CLUB_INDEX_GROUP_ID"],
                "club-indexer"
            );
            _clubIndexDlqTopic = GetOrDefault(
                ["CLUB_INDEX_DLQ_TOPIC"],
                "club-index-events-dlq"
            );
            _clubPostIndexTopic = GetOrDefault(
                ["CLUB_POST_INDEX_TOPIC"],
                "clubpost-index-events"
            );
            _clubPostIndexGroupId = GetOrDefault(
                ["CLUB_POST_INDEX_GROUP_ID"],
                "clubpost-indexer"
            );
            _clubPostIndexDlqTopic = GetOrDefault(
                ["CLUB_POST_INDEX_DLQ_TOPIC"],
                "clubpost-index-events-dlq"
            );
            _eventIndexTopic = GetOrDefault(
                ["EVENT_INDEX_TOPIC"],
                "event-index-events"
            );
            _eventIndexGroupId = GetOrDefault(
                ["EVENT_INDEX_GROUP_ID"],
                "event-indexer"
            );
            _eventIndexDlqTopic = GetOrDefault(
                ["EVENT_INDEX_DLQ_TOPIC"],
                "event-index-events-dlq"
            );
            _emailTopic = GetOrDefault(["EMAIL_TOPIC"], "eventxperience-email");
            _emailGroupId = GetOrDefault(["EMAIL_GROUP_ID"], "email-worker");
            _emailDlqTopic = GetOrDefault(["EMAIL_DLQ_TOPIC"], "eventxperience-email-dlq");
            _smsTopic = GetOrDefault(["SMS_TOPIC"], "eventxperience-sms");
            _smsGroupId = GetOrDefault(["SMS_GROUP_ID"], "sms-worker");
            _smsDlqTopic = GetOrDefault(["SMS_DLQ_TOPIC"], "eventxperience-sms-dlq");
            _emailStatusTopic = GetOrDefault(
                ["EMAIL_STATUS_TOPIC"],
                "eventxperience-email-status"
            );
            _emailStatusGroupId = GetOrDefault(
                ["EMAIL_STATUS_GROUP_ID"],
                "event-invitation-status-updater"
            );
            _mediaValidationTopic = GetOrDefault(
                ["MEDIA_VALIDATION_TOPIC"],
                "eventxperience-media-validation"
            );
            _mediaValidationGroupId = GetOrDefault(["MEDIA_VALIDATION_GROUP_ID"], "media-worker");
            _mediaValidationDlqTopic = GetOrDefault(
                ["MEDIA_VALIDATION_DLQ_TOPIC"],
                "eventxperience-media-validation-dlq"
            );
            _mediaValidationStatusTopic = GetOrDefault(
                ["MEDIA_VALIDATION_STATUS_TOPIC"],
                "eventxperience-media-validation-status"
            );
            _mediaValidationStatusGroupId = GetOrDefault(
                ["MEDIA_VALIDATION_STATUS_GROUP_ID"],
                "media-validation-status-updater"
            );
            _securityHistoryTopic = GetOrDefault(
                ["SECURITY_HISTORY_TOPIC"],
                "eventxperience-security-history"
            );
            _securityHistoryGroupId = GetOrDefault(["SECURITY_HISTORY_GROUP_ID"], "security-history-worker");
            _securityHistoryDlqTopic = GetOrDefault(
                ["SECURITY_HISTORY_DLQ_TOPIC"],
                "eventxperience-security-history-dlq"
            );
            _twilioAccountSid = GetOptional(["TWILIO_ACCOUNT_SID"]);
            _twilioAuthToken = GetOptional(["TWILIO_AUTH_TOKEN"]);
            _twilioMessagingServiceSid = GetOptional(["TWILIO_MESSAGING_SERVICE_SID"]);
            _twilioFromPhoneNumber = GetOptional(["TWILIO_FROM_PHONE_NUMBER"]);
            _authSmsMfaEnrollmentEnabled = GetBoolOrDefault(
                ["AUTH_SMS_MFA_ENROLLMENT_ENABLED"],
                true
            );

            _totpEncryptionKey = GetOrDefault(
                ["AUTH_TOTP_ENCRYPTION_KEY"],
                DefaultTotpEncryptionKey
            );
            // Decrypt-only keys from an overlapping rotation; see TotpSecretProtector.
            _totpEncryptionKeysPrevious = ParseList(GetOptional(["AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS"]));

            _appEnvironment = AppEnvironmentName.Resolve(Environment.GetEnvironmentVariable);
            _logLevel = GetOrDefault(["LOG_LEVEL"], "info").ToLowerInvariant();
        }

        private static void TryLoadEnvFile()
        {
            if (_runningInContainer)
            {
                Logger.Info(
                    "Running in container; skipping .env file discovery and using injected environment variables."
                );
                return;
            }

            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!EnvFileLoader.LoadNearestAndParentEnvFiles(baseDir))
                Logger.Debug("No .env file found in directory hierarchy; using system environment variables.");
        }

        private static string? GetOptional(params string[] keys)
        {
            foreach (var key in keys)
            {
                var val = Environment.GetEnvironmentVariable(key);

                if (!string.IsNullOrWhiteSpace(val))
                    return val;
            }

            Logger.Debug(
                $"Optional environment variable(s) not set: {string.Join(", ", keys)}."
            );
            return null;
        }

        private static string GetOrDefault(string[] keys, string fallback) =>
            GetOptional(keys) ?? fallback;

        // Like GetOrDefault, but records whether the value was actually supplied, so
        // Validate() can tell a configured value from the development fallback.
        private static string GetRequiredOrDefault(string requiredName, string[] keys, string fallback)
        {
            var value = GetOptional(keys);
            if (value is null)
                return fallback;

            _configuredRequiredKeys.Add(requiredName);
            return value;
        }

        private static IReadOnlyList<string> ParseList(string? rawValue) =>
            string.IsNullOrWhiteSpace(rawValue)
                ? []
                : rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static bool GetBoolOrDefault(string[] keys, bool fallback)
        {
            var rawValue = GetOptional(keys);
            if (string.IsNullOrWhiteSpace(rawValue))
                return fallback;

            if (bool.TryParse(rawValue, out var parsed))
                return parsed;

            throw new InvalidOperationException(
                $"Environment variable '{string.Join(", ", keys)}' must be 'true' or 'false'."
            );
        }

        private static bool IsRunningInContainer()
        {
            return bool.TryParse(
                    Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"),
                    out var running
                ) && running;
        }

        public static string DbConnectionString => _dbConnectionString;
        public static string RedisConnection => _redisConnection;
        public static string JwtSecretKeyAccess => _jwtSecretKeyAccess;
        public static IReadOnlyList<string> JwtSecretKeyAccessPrevious => _jwtSecretKeyAccessPrevious;
        public static string JwtSecretKeyVerification => _jwtSecretKeyVerification;
        public static string? Email => _email;
        public static string? Password => _password;
        public static string? SmtpServer => _smtpServer;
        public static int SmtpPort => _smtpPort;
        public static string FrontendBaseUrl => _frontendBaseUrl;
        public static string? MicrosoftClientId => _microsoftClientId;
        public static string? GoogleClientId => _googleClientId;
        public static string? GoogleClientSecret => _googleClientSecret;
        public static string? AppleClientId => _appleClientId;
        public static string? MicrosoftTenantId => _microsoftTenantId;
        public static string? AzureStorageConnectionString => _azureStorageConnectionString;
        public static string? AzureStorageContainerName => _azureStorageContainerName;
        public static string AzureStorageQuarantineContainerName => _azureStorageQuarantineContainerName;
        public static string? ElasticsearchUrl => _elasticsearchUrl;
        public static string KafkaBootstrapServers => _kafkaBootstrapServers;
        public static string ClubIndexTopic => _clubIndexTopic;
        public static string ClubIndexGroupId => _clubIndexGroupId;
        public static string ClubIndexDlqTopic => _clubIndexDlqTopic;
        public static string ClubPostIndexTopic => _clubPostIndexTopic;
        public static string ClubPostIndexGroupId => _clubPostIndexGroupId;
        public static string ClubPostIndexDlqTopic => _clubPostIndexDlqTopic;
        public static string EventIndexTopic => _eventIndexTopic;
        public static string EventIndexGroupId => _eventIndexGroupId;
        public static string EventIndexDlqTopic => _eventIndexDlqTopic;
        public static string EmailTopic => _emailTopic;
        public static string EmailGroupId => _emailGroupId;
        public static string EmailDlqTopic => _emailDlqTopic;
        public static string SmsTopic => _smsTopic;
        public static string SmsGroupId => _smsGroupId;
        public static string SmsDlqTopic => _smsDlqTopic;
        public static string EmailStatusTopic => _emailStatusTopic;
        public static string EmailStatusGroupId => _emailStatusGroupId;
        public static string MediaValidationTopic => _mediaValidationTopic;
        public static string MediaValidationGroupId => _mediaValidationGroupId;
        public static string MediaValidationDlqTopic => _mediaValidationDlqTopic;
        public static string MediaValidationStatusTopic => _mediaValidationStatusTopic;
        public static string MediaValidationStatusGroupId => _mediaValidationStatusGroupId;
        public static string SecurityHistoryTopic => _securityHistoryTopic;
        public static string SecurityHistoryGroupId => _securityHistoryGroupId;
        public static string SecurityHistoryDlqTopic => _securityHistoryDlqTopic;
        public static string? TwilioAccountSid => _twilioAccountSid;
        public static string? TwilioAuthToken => _twilioAuthToken;
        public static string? TwilioMessagingServiceSid => _twilioMessagingServiceSid;
        public static string? TwilioFromPhoneNumber => _twilioFromPhoneNumber;
        public static bool AuthSmsMfaEnrollmentEnabled => _authSmsMfaEnrollmentEnabled;
        public static bool AuthSmsMfaEnforcementEnabled =>
            GetBoolOrDefault(["AUTH_SMS_MFA_ENFORCEMENT_ENABLED"], false);
        public static bool AuthSmsMfaStepUpSmsEnabled =>
            GetBoolOrDefault(["AUTH_SMS_MFA_STEP_UP_SMS_ENABLED"], true);
        public static string TotpEncryptionKey => _totpEncryptionKey;
        public static IReadOnlyList<string> TotpEncryptionKeysPrevious => _totpEncryptionKeysPrevious;
        public static bool AuthTotpMfaEnrollmentEnabled =>
            GetBoolOrDefault(["AUTH_TOTP_MFA_ENROLLMENT_ENABLED"], true);
        public static bool AuthTotpMfaStepUpEnabled =>
            GetBoolOrDefault(["AUTH_TOTP_MFA_STEP_UP_ENABLED"], true);
        public static string AppEnvironment => _appEnvironment;
        public static bool IsNonProduction => AppEnvironmentName.IsNonProduction(_appEnvironment);
        public static string LogLevel => _logLevel;

        /// <summary>
        /// Loads any local <c>.env</c> file into the process environment. Call it before the host
        /// builds its configuration: the environment-variable providers take a snapshot when they
        /// are built, so values loaded later would be visible here but not through
        /// <see cref="IConfiguration"/> (the environment name, <c>Cors__Origins__0</c>, and so on).
        /// </summary>
        public static void Load()
        {
            // Touching the class runs the static constructor, which does the loading.
        }

        public static void Validate()
        {
            if (IsNonProduction)
            {
                Logger.Warn($"Skipping environment validation ({_appEnvironment} environment).");
                return;
            }

            var missing = new[] { "DB_CONNECTION_STRING", "REDIS_URL", "JWT_SECRET_ACCESS", "JWT_SECRET_VERIFICATION" }
                .Where(name => !_configuredRequiredKeys.Contains(name))
                .ToList();

            if (string.IsNullOrWhiteSpace(_azureStorageConnectionString))
                missing.Add("AZURE_STORAGE_CONNECTION_STRING");
            if (string.IsNullOrWhiteSpace(_azureStorageContainerName))
                missing.Add("AZURE_STORAGE_CONTAINER_NAME");

            if (missing.Count > 0)
                throw new InvalidOperationException(
                    $"Missing required environment variables: {string.Join(", ", missing)}"
                );

            if (IsPublishedSecret(_jwtSecretKeyAccess) || IsPublishedSecret(_jwtSecretKeyVerification))
            {
                throw new InvalidOperationException(
                    "Production JWT secrets must be configured and cannot use fallback values."
                );
            }

            if (System.Text.Encoding.UTF8.GetByteCount(_jwtSecretKeyAccess) < JwtSigningKeyRing.MinimumSecretBytes)
                throw new InvalidOperationException(
                    $"JWT_SECRET_ACCESS must be at least {JwtSigningKeyRing.MinimumSecretBytes} bytes."
                );

            if (System.Text.Encoding.UTF8.GetByteCount(_jwtSecretKeyVerification) < JwtSigningKeyRing.MinimumSecretBytes)
                throw new InvalidOperationException(
                    $"JWT_SECRET_VERIFICATION must be at least {JwtSigningKeyRing.MinimumSecretBytes} bytes."
                );

            if (string.Equals(_jwtSecretKeyAccess, _jwtSecretKeyVerification, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "JWT_SECRET_ACCESS and JWT_SECRET_VERIFICATION must be different keys."
                );

            foreach (var previous in _jwtSecretKeyAccessPrevious)
            {
                if (IsPublishedSecret(previous) || previous == _jwtSecretKeyAccess)
                    throw new InvalidOperationException(
                        "JWT_SECRET_ACCESS_PREVIOUS cannot contain the fallback value or the active JWT_SECRET_ACCESS."
                    );

                if (System.Text.Encoding.UTF8.GetByteCount(previous) < JwtSigningKeyRing.MinimumSecretBytes)
                    throw new InvalidOperationException(
                        $"Each JWT_SECRET_ACCESS_PREVIOUS key must be at least {JwtSigningKeyRing.MinimumSecretBytes} bytes."
                    );
            }

            if (IsPublishedSecret(_totpEncryptionKey))
                throw new InvalidOperationException(
                    "AUTH_TOTP_ENCRYPTION_KEY must be configured for production and cannot use the fallback value."
                );

            try
            {
                var totpKeyBytes = Convert.FromBase64String(_totpEncryptionKey);
                if (totpKeyBytes.Length != 32)
                    throw new InvalidOperationException(
                        "AUTH_TOTP_ENCRYPTION_KEY must decode to exactly 32 bytes (256-bit AES key)."
                    );
            }
            catch (FormatException)
            {
                throw new InvalidOperationException("AUTH_TOTP_ENCRYPTION_KEY is not valid base64.");
            }

            foreach (var previous in _totpEncryptionKeysPrevious)
            {
                if (IsPublishedSecret(previous) || previous == _totpEncryptionKey)
                    throw new InvalidOperationException(
                        "AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS cannot contain the fallback value or the active AUTH_TOTP_ENCRYPTION_KEY."
                    );

                try
                {
                    if (Convert.FromBase64String(previous).Length != 32)
                        throw new InvalidOperationException(
                            "Each AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS key must decode to exactly 32 bytes."
                        );
                }
                catch (FormatException)
                {
                    throw new InvalidOperationException("An AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS key is not valid base64.");
                }
            }

            Logger.Info("Environment variables validated successfully.");
        }

        private static bool IsPublishedSecret(string value) =>
            PublishedSecrets.Contains(value)
            || value.StartsWith(PlaceholderSecretPrefix, StringComparison.OrdinalIgnoreCase);
    }
}






