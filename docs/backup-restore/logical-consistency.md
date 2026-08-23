# Logical backup consistency and application maintenance

`OnlineBestEffort` is the default and backward-compatible logical mode. Citus Manager captures the coordinator-visible topology before the dump and compares its fingerprint after archive validation. This detects DDL/topology drift; it does not create a global snapshot across independent PostgreSQL instances and is always labeled `BestEffortLogical`.

`QuiescedWrites` requires `Backup:Maintenance` to identify one fixed HTTPS webhook endpoint. The endpoint host must exactly match `AllowedHosts`; redirects are disabled. The authentication token belongs in protected runtime configuration (for example an environment variable), not source control. Backup policy and run requests cannot provide or override a URL, header, token, or command.

The provider contract is typed:

- `enter` must return `accepted=true`, a non-empty lease ID, and a non-empty evidence ID.
- Citus Manager first persists an enter intent keyed by run ID, then persists the provider, lease, evidence, entry time, release attempts, and release result before starting the dump. If it crashes between the remote enter and the evidence response, startup sends an idempotent lease-less exit keyed by run ID.
- Only then does the run change from `BestEffortLogical` to `QuiescedLogical`.
- `exit` receives the persisted lease and runs with a fresh bounded token in `finally`, independent of backup cancellation.
- Startup reconciliation retries `exit` for interrupted runs. Failure marks the run failed, writes an audit event, and logs a critical operator-action message.

Example configuration (inject `BearerToken` through protected runtime configuration):

```json
{
  "Backup": {
    "Maintenance": {
      "Enabled": true,
      "ProviderId": "production-maintenance-v1",
      "Endpoint": "https://maintenance.example.internal/citus-backup",
      "AllowedHosts": ["maintenance.example.internal"],
      "EnterTimeoutSeconds": 30,
      "ExitTimeoutSeconds": 30
    }
  }
}
```

The integration must make `exit` idempotent and support run-ID reconciliation when `leaseId` is null. An online logical run is never upgraded to strict consistency from `serializable-deferrable`, a user checkbox, a legacy `ApplicationConsistent` database value, or a successful dump exit code.

Restorability is separate from execution status. After actual archive validation (including custom, directory, and optional encrypted globals artifacts) and at least one committed required destination manifest, the run becomes `ArtifactValidated`. It never becomes `RecoverySetValidated` because logical export is not a physical cluster recovery set.
