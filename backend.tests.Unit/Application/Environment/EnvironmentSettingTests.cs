using System.Reflection;
using System.Text.RegularExpressions;
using System.Runtime.Loader;

using FluentAssertions;

using backend.tests.Unit.Support;

namespace backend.tests.Unit.Application.EnvironmentConfig;

[Collection(EnvironmentVariableTestCollection.Name)]
public class EnvironmentSettingTests
{
    [Fact]
    public void Defaults_ShouldBeUsed_WhenEnvironmentVariablesAreMissing()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["DB_CONNECTION_STRING"] = null,
            ["REDIS_URL"] = null,
            ["REDIS_CONNECTION"] = null,
            ["JWT_SECRET_ACCESS"] = null,
            ["JWT_SECRET_KEY"] = null,
            ["JWT_SECRET_VERIFICATION"] = null,
            ["FRONTEND_URL"] = null,
            ["ENVIRONMENT"] = null,
            ["ASPNETCORE_ENVIRONMENT"] = null,
            ["DOTNET_ENVIRONMENT"] = null,
            ["LOG_LEVEL"] = null
        });

        using var harness = EnvironmentSettingHarness.Load();

        harness.GetString("DbConnectionString")
            .Should().Be("Host=localhost;Port=5432;Database=database;Username=postgres;Password=password123");
        harness.GetString("RedisConnection").Should().Be("localhost:6379");
        harness.GetString("JwtSecretKeyAccess").Should().Be("unit_test_secret_12345678901234567890");
        harness.GetString("JwtSecretKeyVerification").Should().Be("unit_test_verification_secret_12345678901234567890");
        harness.GetString("FrontendBaseUrl").Should().Be("http://localhost:3090");
        harness.GetString("AppEnvironment").Should().Be("production");
        harness.GetBool("IsNonProduction").Should().BeFalse();
        harness.GetString("LogLevel").Should().Be("info");
    }

    [Fact]
    public void Validate_ShouldTreatAnUnsetEnvironmentAsProduction()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["ENVIRONMENT"] = null,
            ["ASPNETCORE_ENVIRONMENT"] = null,
            ["DOTNET_ENVIRONMENT"] = null,
            ["DB_CONNECTION_STRING"] = null,
            ["REDIS_URL"] = null,
            ["REDIS_CONNECTION"] = null,
            ["JWT_SECRET_ACCESS"] = null,
            ["JWT_SECRET_KEY"] = null,
            ["JWT_SECRET_VERIFICATION"] = null,
            ["AZURE_STORAGE_CONNECTION_STRING"] = null,
            ["AZURE_STORAGE_CONTAINER_NAME"] = null
        });

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate())
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage(
                "*Missing required environment variables: DB_CONNECTION_STRING, REDIS_URL, JWT_SECRET_ACCESS, " +
                "JWT_SECRET_VERIFICATION, AZURE_STORAGE_CONNECTION_STRING, AZURE_STORAGE_CONTAINER_NAME*");
    }

    [Fact]
    public void AlternateEnvironmentVariables_ShouldBeRespected()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["REDIS_URL"] = null,
            ["REDIS_CONNECTION"] = "redis:6380",
            ["JWT_SECRET_ACCESS"] = null,
            ["JWT_SECRET_KEY"] = "fallback-access-secret",
            ["FRONTEND_URL"] = "https://frontend.test",
            ["MS_CLIENT_ID"] = "ms-client",
            ["ELASTICSEARCH_URL"] = "https://es.test",
            ["KAFKA_BOOTSTRAP_SERVERS"] = "kafka:9092",
            ["EVENT_INDEX_TOPIC"] = "events-topic",
            ["EMAIL_STATUS_GROUP_ID"] = "email-status-group",
            ["LOG_LEVEL"] = "DEBUG"
        });

        using var harness = EnvironmentSettingHarness.Load();

        harness.GetString("RedisConnection").Should().Be("redis:6380");
        harness.GetString("JwtSecretKeyAccess").Should().Be("fallback-access-secret");
        harness.GetString("FrontendBaseUrl").Should().Be("https://frontend.test");
        harness.GetNullableString("MicrosoftClientId").Should().Be("ms-client");
        harness.GetNullableString("ElasticsearchUrl").Should().Be("https://es.test");
        harness.GetString("KafkaBootstrapServers").Should().Be("kafka:9092");
        harness.GetString("EventIndexTopic").Should().Be("events-topic");
        harness.GetString("EmailStatusGroupId").Should().Be("email-status-group");
        harness.GetString("LogLevel").Should().Be("debug");
    }

    [Fact]
    public void NotificationTopics_ShouldFallBackToDefaults_WhenTopicEnvironmentVariablesAreMissing()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["EMAIL_TOPIC"] = null,
            ["SMS_TOPIC"] = null
        });

        using var harness = EnvironmentSettingHarness.Load();

        harness.GetString("EmailTopic").Should().Be("eventxperience-email");
        harness.GetString("SmsTopic").Should().Be("eventxperience-sms");
        harness.GetStringFromType("backend.main.shared.providers.messages.NotificationTopics", "Email")
            .Should().Be("eventxperience-email");
        harness.GetStringFromType("backend.main.shared.providers.messages.NotificationTopics", "Sms")
            .Should().Be("eventxperience-sms");
    }

    [Fact]
    public void NotificationTopics_ShouldUseConfiguredTopicNames_WhenEnvironmentVariablesArePresent()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["EMAIL_TOPIC"] = "custom-email-topic",
            ["SMS_TOPIC"] = "custom-sms-topic"
        });

        using var harness = EnvironmentSettingHarness.Load();

        harness.GetString("EmailTopic").Should().Be("custom-email-topic");
        harness.GetString("SmsTopic").Should().Be("custom-sms-topic");
        harness.GetStringFromType("backend.main.shared.providers.messages.NotificationTopics", "Email")
            .Should().Be("custom-email-topic");
        harness.GetStringFromType("backend.main.shared.providers.messages.NotificationTopics", "Sms")
            .Should().Be("custom-sms-topic");
    }


    [Fact]
    public void AzureStorageQuarantineContainerName_ShouldDefault_AndRespectConfiguredOverride()
    {
        using (new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["AZURE_STORAGE_QUARANTINE_CONTAINER_NAME"] = null
        }))
        using (var defaultHarness = EnvironmentSettingHarness.Load())
        {
            defaultHarness.GetString("AzureStorageQuarantineContainerName").Should().Be("event-assets-quarantine");
        }

        using var configuredScope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["AZURE_STORAGE_QUARANTINE_CONTAINER_NAME"] = "uploads-private"
        });
        using var configuredHarness = EnvironmentSettingHarness.Load();

        configuredHarness.GetString("AzureStorageQuarantineContainerName").Should().Be("uploads-private");
    }

    [Fact]
    public void AuthSmsMfaEnrollmentEnabled_ShouldDefaultToTrue_AndRespectConfiguredOverrides()
    {
        using var defaultScope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["AUTH_SMS_MFA_ENROLLMENT_ENABLED"] = null
        });

        using (var defaultHarness = EnvironmentSettingHarness.Load())
        {
            defaultHarness.GetBool("AuthSmsMfaEnrollmentEnabled").Should().BeTrue();
        }

        using var disabledScope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["AUTH_SMS_MFA_ENROLLMENT_ENABLED"] = "false"
        });

        using var disabledHarness = EnvironmentSettingHarness.Load();
        disabledHarness.GetBool("AuthSmsMfaEnrollmentEnabled").Should().BeFalse();
    }

    [Fact]
    public void Validate_ShouldSkipInTestEnvironment()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["ENVIRONMENT"] = "test"
        });

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate()).Should().NotThrow();
    }

    [Fact]
    public void Validate_ShouldThrowWhenRequiredProductionValuesAreMissing()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["ENVIRONMENT"] = "production",
            ["DB_CONNECTION_STRING"] = "Server=db;Database=prod;",
            ["REDIS_URL"] = "redis:6379",
            ["JWT_SECRET_ACCESS"] = "production-access-secret-1234567890",
            ["JWT_SECRET_VERIFICATION"] = "production-verification-secret-1234567890",
            ["AZURE_STORAGE_CONNECTION_STRING"] = null,
            ["AZURE_STORAGE_CONTAINER_NAME"] = null
        });

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate())
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage("*Missing required environment variables: AZURE_STORAGE_CONNECTION_STRING, AZURE_STORAGE_CONTAINER_NAME*");
    }

    [Theory]
    [InlineData("JWT_SECRET_ACCESS", "unit_test_secret_12345678901234567890")]
    [InlineData("JWT_SECRET_ACCESS", "amazing_secret_key_yup_yes_abcdef123")]
    [InlineData("JWT_SECRET_ACCESS", "change_me_access_secret_12345678901234567890")]
    [InlineData("JWT_SECRET_ACCESS", "change_me_dev_secret")]
    [InlineData("JWT_SECRET_ACCESS", "CHANGE_ME_any_other_placeholder_value_123456")]
    [InlineData("JWT_SECRET_VERIFICATION", "unit_test_verification_secret_12345678901234567890")]
    [InlineData("JWT_SECRET_VERIFICATION", "amazing_verification_secret_yup_yes_abcdef123")]
    [InlineData("JWT_SECRET_VERIFICATION", "change_me_verification_secret_12345678901234567890")]
    public void Validate_ShouldRejectPublishedJwtSecrets(string variable, string publishedValue)
    {
        var configuration = ProductionConfiguration(null);
        configuration[variable] = publishedValue;
        using var scope = new EnvironmentVariableScope(configuration);

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate())
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage("*Production JWT secrets must be configured and cannot use fallback values.*");
    }

    [Theory]
    [InlineData("JWT_SECRET_ACCESS", "*JWT_SECRET_ACCESS must be at least 32 bytes*")]
    [InlineData("JWT_SECRET_VERIFICATION", "*JWT_SECRET_VERIFICATION must be at least 32 bytes*")]
    public void Validate_ShouldRejectShortJwtSecrets(string variable, string message)
    {
        var configuration = ProductionConfiguration(null);
        configuration[variable] = "short-but-not-a-placeholder-31b";
        using var scope = new EnvironmentVariableScope(configuration);

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate())
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage(message);
    }

    [Fact]
    public void Validate_ShouldRejectReusingTheAccessSecretForVerification()
    {
        var configuration = ProductionConfiguration(null);
        configuration["JWT_SECRET_VERIFICATION"] = configuration["JWT_SECRET_ACCESS"];
        using var scope = new EnvironmentVariableScope(configuration);

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate())
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage("*JWT_SECRET_ACCESS and JWT_SECRET_VERIFICATION must be different keys*");
    }

    [Fact]
    public void Validate_ShouldRejectTheFallbackTotpKey()
    {
        var configuration = ProductionConfiguration(null);
        configuration["AUTH_TOTP_ENCRYPTION_KEY"] = null;
        using var scope = new EnvironmentVariableScope(configuration);

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate())
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage("*AUTH_TOTP_ENCRYPTION_KEY must be configured for production*");
    }

    [Fact]
    public void Validate_ShouldRejectTheJwtSecretsCommittedInEnvExample()
    {
        var committed = ReadEnvExample();
        var configuration = ProductionConfiguration(null);
        configuration["JWT_SECRET_ACCESS"] = committed["JWT_SECRET_ACCESS"];
        configuration["JWT_SECRET_VERIFICATION"] = committed["JWT_SECRET_VERIFICATION"];
        using var scope = new EnvironmentVariableScope(configuration);

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate())
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage("*cannot use fallback values*");
    }

    [Theory]
    [InlineData("docker-compose.yml")]
    [InlineData("eventxperience.yml")]
    public void DeploymentFiles_ShouldNotCommitSecretValues(string fileName)
    {
        var content = File.ReadAllText(Path.Combine(FindRepositoryRoot(), fileName));
        const string secretNames =
            "JWT_SECRET_ACCESS|JWT_SECRET_ACCESS_PREVIOUS|JWT_SECRET_KEY|JWT_SECRET_VERIFICATION|" +
            "AUTH_TOTP_ENCRYPTION_KEY|AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS|AUTH_SECURITY_EVENTS_HASH_KEY|" +
            "AUTH_RECOVERY_CODE_PEPPER|POSTGRES_PASSWORD|DB_CONNECTION_STRING";

        // Compose: a secret variable must not carry a non-empty ${VAR:-fallback}.
        Regex.IsMatch(content, $@"\$\{{({secretNames}):-[^}}]+\}}")
            .Should().BeFalse($"{fileName} must not supply a fallback secret value");
        // Kubernetes: a secret variable must come from a secretKeyRef, not an inline value.
        Regex.IsMatch(content, $@"name:\s*({secretNames})\s*\r?\n\s*value:")
            .Should().BeFalse($"{fileName} must not inline a secret value");
        // Compose/Kubernetes key: value form with a literal.
        Regex.IsMatch(content, $@"^\s*({secretNames}):\s*""?[^$""\s]", RegexOptions.Multiline)
            .Should().BeFalse($"{fileName} must not hard-code a secret value");
    }

    [Fact]
    public void Validate_ShouldSucceedWhenProductionConfigurationIsComplete()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["ENVIRONMENT"] = "production",
            ["DB_CONNECTION_STRING"] = "Server=db;Database=prod;",
            ["REDIS_URL"] = "redis:6379",
            ["JWT_SECRET_ACCESS"] = "production-access-secret-1234567890",
            ["JWT_SECRET_VERIFICATION"] = "production-verification-secret-1234567890",
            ["AZURE_STORAGE_CONNECTION_STRING"] = "UseDevelopmentStorage=true",
            ["AZURE_STORAGE_CONTAINER_NAME"] = "images",
            ["AUTH_TOTP_ENCRYPTION_KEY"] = "cHJvZHVjdGlvbl90b3RwX2tleV8zMmJ5dGVzMTIzNDU="
        });

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate()).Should().NotThrow();
    }

    [Theory]
    [InlineData("production-access-secret-1234567890", "*cannot contain the fallback value or the active JWT_SECRET_ACCESS*")]
    [InlineData("unit_test_secret_12345678901234567890", "*cannot contain the fallback value or the active JWT_SECRET_ACCESS*")]
    [InlineData("too-short-previous-key", "*must be at least 32 bytes*")]
    public void Validate_ShouldRejectUnsafePreviousJwtAccessKeys(string previous, string message)
    {
        using var scope = new EnvironmentVariableScope(ProductionConfiguration(previous));

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate())
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage(message);
    }

    [Fact]
    public void JwtSecretKeyAccessPrevious_ShouldParseACommaSeparatedListOfValidationKeys()
    {
        using var scope = new EnvironmentVariableScope(
            ProductionConfiguration(" retired-access-secret-a-1234567890abcdef ,, retired-access-secret-b-1234567890abcdef"));

        using var harness = EnvironmentSettingHarness.Load();

        harness.GetStrings("JwtSecretKeyAccessPrevious").Should().Equal(
            "retired-access-secret-a-1234567890abcdef",
            "retired-access-secret-b-1234567890abcdef");
        harness.Invoking(h => h.Validate()).Should().NotThrow();
    }

    [Theory]
    [InlineData("cHJvZHVjdGlvbl90b3RwX2tleV8zMmJ5dGVzMTIzNDU=", "*cannot contain the fallback value or the active AUTH_TOTP_ENCRYPTION_KEY*")]
    [InlineData("dW5pdF90ZXN0X3RvdHBfZW5jcnlwdGlvbl9rZXkxMjM=", "*cannot contain the fallback value or the active AUTH_TOTP_ENCRYPTION_KEY*")]
    [InlineData("c2hvcnQ=", "*must decode to exactly 32 bytes*")]
    [InlineData("not base64!", "*is not valid base64*")]
    public void Validate_ShouldRejectUnsafePreviousTotpKeys(string previous, string message)
    {
        var configuration = ProductionConfiguration(null);
        configuration["AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS"] = previous;
        using var scope = new EnvironmentVariableScope(configuration);

        using var harness = EnvironmentSettingHarness.Load();

        harness.Invoking(h => h.Validate())
            .Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage(message);
    }

    [Fact]
    public void TotpEncryptionKeysPrevious_ShouldParseACommaSeparatedListOfDecryptOnlyKeys()
    {
        var configuration = ProductionConfiguration(null);
        configuration["AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS"] =
            "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=, ZWZnaGlqa2xtbm9wcXJzdHV2d3h5ejAxMjM0NTY3ODk=";
        using var scope = new EnvironmentVariableScope(configuration);

        using var harness = EnvironmentSettingHarness.Load();

        harness.GetStrings("TotpEncryptionKeysPrevious").Should().Equal(
            "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "ZWZnaGlqa2xtbm9wcXJzdHV2d3h5ejAxMjM0NTY3ODk=");
        harness.Invoking(h => h.Validate()).Should().NotThrow();
    }

    private static Dictionary<string, string?> ProductionConfiguration(string? previousAccessKeys) => new()
    {
        ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
        ["ENVIRONMENT"] = "production",
        ["DB_CONNECTION_STRING"] = "Server=db;Database=prod;",
        ["REDIS_URL"] = "redis:6379",
        ["JWT_SECRET_ACCESS"] = "production-access-secret-1234567890",
        ["JWT_SECRET_ACCESS_PREVIOUS"] = previousAccessKeys,
        ["JWT_SECRET_VERIFICATION"] = "production-verification-secret-1234567890",
        ["AZURE_STORAGE_CONNECTION_STRING"] = "UseDevelopmentStorage=true",
        ["AZURE_STORAGE_CONTAINER_NAME"] = "images",
        ["AUTH_TOTP_ENCRYPTION_KEY"] = "cHJvZHVjdGlvbl90b3RwX2tleV8zMmJ5dGVzMTIzNDU="
    };

    private static Dictionary<string, string> ReadEnvExample() =>
        File.ReadAllLines(Path.Combine(FindRepositoryRoot(), ".env.example"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#') && line.Contains('='))
            .Select(line => line.Split('=', 2))
            .GroupBy(parts => parts[0])
            .ToDictionary(group => group.Key, group => group.Last()[1]);

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "backend.sln")))
                return directory.FullName;
        }

        throw new InvalidOperationException("Could not locate the repository root (backend.sln).");
    }

    private sealed class EnvironmentSettingHarness : IDisposable
    {
        private readonly AssemblyLoadContext _loadContext;
        private readonly Type _type;
        private readonly Assembly _assembly;

        private EnvironmentSettingHarness(AssemblyLoadContext loadContext, Assembly assembly, Type type)
        {
            _loadContext = loadContext;
            _assembly = assembly;
            _type = type;
        }

        public static EnvironmentSettingHarness Load()
        {
            var assemblyPath = Path.Combine(AppContext.BaseDirectory, "backend.dll");
            var loadContext = new IsolatedBackendLoadContext(assemblyPath);
            var assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
            var type = assembly.GetType("backend.main.application.environment.EnvironmentSetting", throwOnError: true)!;
            return new EnvironmentSettingHarness(loadContext, assembly, type);
        }

        public string GetString(string propertyName) =>
            (string)_type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        public string? GetNullableString(string propertyName) =>
            (string?)_type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Static)!.GetValue(null);

        public IReadOnlyList<string> GetStrings(string propertyName) =>
            (IReadOnlyList<string>)_type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        public bool GetBool(string propertyName) =>
            (bool)_type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        public string GetStringFromType(string typeName, string propertyName)
        {
            var targetType = _assembly.GetType(typeName, throwOnError: true)!;
            return (string)targetType.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        }

        public void Validate() =>
            _type.GetMethod("Validate", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);

        public void Dispose()
        {
            _loadContext.Unload();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    private sealed class IsolatedBackendLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public IsolatedBackendLoadContext(string mainAssemblyPath)
            : base(isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path == null ? null : LoadFromAssemblyPath(path);
        }
    }

    private sealed class EnvironmentVariableScope : IDisposable
    {
        private readonly Dictionary<string, string?> _originals = new();

        public EnvironmentVariableScope(IReadOnlyDictionary<string, string?> values)
        {
            foreach (var pair in values)
            {
                _originals[pair.Key] = Environment.GetEnvironmentVariable(pair.Key);
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }

        public void Dispose()
        {
            foreach (var pair in _originals)
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }
    }
}


