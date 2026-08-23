using CitusManager.Models;
using CitusManager.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CitusManager.Controllers;

[Authorize]
public sealed class BackupsController(IBackupService backups, IRecoveryFeatureGate featureGate) : Controller
{
    [HttpGet("/Backups/Cluster/{clusterId:guid}")]
    public async Task<IActionResult> Cluster(Guid clusterId, CancellationToken cancellationToken)
    {
        var page = await backups.GetClusterPageAsync(clusterId, cancellationToken);
        return page is null ? NotFound() : View(new BackupClusterViewModel(page,
            await featureGate.ListAsync(clusterId, cancellationToken)));
    }
}
