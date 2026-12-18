using Azure.Core;
using Azure.Identity;

namespace Hub.Common.Security;

public static class AzureCredentialFactory
{
    /// <summary>
    /// In a pod, the Workload ID webhook injects <c>AZURE_FEDERATED_TOKEN_FILE</c>: use exactly that credential
    /// rather than probing the default chain (IMDS, developer tools) with long timeouts. A pod without the token
    /// file (missing <c>azure.workload.identity/use</c> label or service account annotation) fails immediately
    /// with an actionable message. Outside Kubernetes (local dev against a real account) the default chain is used.
    /// </summary>
    public static TokenCredential Create()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AZURE_FEDERATED_TOKEN_FILE")))
        {
            return new WorkloadIdentityCredential();
        }

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST")))
        {
            throw new InvalidOperationException(
                "Running in Kubernetes without a Workload ID token (AZURE_FEDERATED_TOKEN_FILE is not set). " +
                "Check the pod label azure.workload.identity/use=\"true\" and the service account's " +
                "azure.workload.identity/client-id annotation.");
        }

        return new DefaultAzureCredential();
    }
}
