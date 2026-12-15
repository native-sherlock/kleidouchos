namespace Kleidouchos.AwsSecretsManager;

/// <summary>
/// The <c>aws-secrets-manager</c> provider: AWS Secrets Manager, through the AWS SDK for .NET. It lives in a
/// package of its own, so using the others never installs AWS's SDK, and .NET loads this assembly only when
/// code uses it: call <see cref="Register"/> once, before <see cref="SecretStore.Open(Config)"/>.
/// </summary>
public static class AwsSecretsManager
{
    /// <summary>
    /// Registers the provider <c>aws-secrets-manager</c>. Calling it again is harmless. Its setting
    /// <c>region</c> is optional: by default the SDK's own (<c>AWS_REGION</c>). The SDK's own settings, such as
    /// <c>AWS_ENDPOINT_URL</c>, the shared credentials file and its default credential chain, apply too.
    /// </summary>
    public static void Register() => SecretStore.Register("aws-secrets-manager", SecretsManagerProvider.Create);
}
