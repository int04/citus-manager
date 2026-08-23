(() => {
  "use strict";
  const token = document.querySelector("#backup-antiforgery input")?.value;
  const feedback = document.getElementById("backup-feedback");
  const live = document.getElementById("backup-live-status");
  const headers = { "Content-Type": "application/json", "RequestVerificationToken": token || "" };
  const terminal = new Set(["Succeeded", "PartialSucceeded", "Failed", "Cancelled", "RecoveryRequired", "RecoveryResolved"]);
  const i18nNode = document.getElementById("backup-i18n-data");
  let i18n = {};
  try { i18n = JSON.parse(i18nNode?.textContent || "{}"); } catch { /* Resource JSON is optional. */ }
  const message = (key, ...values) => values.reduce(
    (text, value, index) => text.replaceAll(`{${index}}`, String(value)),
    i18n[key] || key);
  const localizedStatus = status => i18n[`status${status}`] || status;
  const localizedPhase = phase => {
    const key = `phase${String(phase || "").replace(/[^a-z0-9]/gi, "")}`;
    return i18n[key] || i18n[`status${phase}`] || phase;
  };

  const formatBytes = value => {
    let bytes = Math.max(0, Number(value) || 0), unit = 0;
    const units = ["B", "KiB", "MiB", "GiB", "TiB"];
    while (bytes >= 1024 && unit < units.length - 1) { bytes /= 1024; unit += 1; }
    return `${bytes.toLocaleString(undefined, { maximumFractionDigits: 2 })} ${units[unit]}`;
  };
  const browserTimeZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  const timeZoneOffset = timeZone => {
    try {
      const value = new Intl.DateTimeFormat("en", { timeZone, timeZoneName: "longOffset" })
        .formatToParts(new Date()).find(part => part.type === "timeZoneName")?.value;
      return value === "GMT" ? "UTC+00:00" : String(value || "").replace("GMT", "UTC");
    } catch { return ""; }
  };
  const syncTimeZoneOffset = input => {
    const output = input?.closest(".field")?.querySelector("[data-timezone-offset]");
    if (output) output.textContent = timeZoneOffset(input.value);
  };
  const applyBrowserTimeZone = input => {
    if (!input || input.dataset.timezoneDefault !== "true" || !browserTimeZone) return;
    input.value = browserTimeZone;
    const list = input.list;
    if (list && !Array.from(list.options).some(option => option.value === browserTimeZone)) {
      const option = document.createElement("option");
      option.value = browserTimeZone;
      list.append(option);
    }
    syncTimeZoneOffset(input);
  };
  document.querySelectorAll('[name="timeZone"]').forEach(input => {
    applyBrowserTimeZone(input);
    syncTimeZoneOffset(input);
    input.addEventListener("input", () => syncTimeZoneOffset(input));
    input.addEventListener("change", () => syncTimeZoneOffset(input));
  });
  const showFeedback = (message, danger = false) => {
    const target = document.querySelector("dialog[open] [data-dialog-feedback]") || feedback;
    if (!target) return;
    target.textContent = message;
    target.classList.remove("hidden", "success", "danger");
    target.classList.add(danger ? "danger" : "success");
    target.focus();
  };
  const problem = async response => {
    try { const body = await response.json(); return body.detail || body.title || message("requestFailed", response.status); }
    catch { return message("requestFailed", response.status); }
  };
  const request = async (url, method, body = {}) => {
    const response = await fetch(url, { method, credentials: "same-origin", headers, body: JSON.stringify(body) });
    if (!response.ok) throw new Error(await problem(response));
    return response.status === 204 ? null : response.json();
  };
  const setBusy = (button, busy, busyLabel) => {
    if (!button) return;
    const label = button.querySelector("span") || button;
    if (!button.dataset.idleLabel) button.dataset.idleLabel = label.textContent;
    button.disabled = busy;
    button.setAttribute("aria-busy", String(busy));
    label.textContent = busy ? busyLabel : button.dataset.idleLabel;
  };
  const statusClass = status => ["Succeeded", "RecoveryResolved"].includes(status) ? "success" :
    ["PartialSucceeded", "RetryScheduled", "RecoveryRequired"].includes(status) ? "warning" :
      ["Failed", "Cancelled"].includes(status) ? "danger" : "neutral";
  const updateText = (row, field, text) => { const node = row.querySelector(`[data-field="${field}"]`); if (node) node.textContent = text || ""; };
  const renderDestinations = (row, destinations) => {
    const stack = row.querySelector('[data-field="destinations"]');
    if (!stack || !Array.isArray(destinations)) return;
    stack.replaceChildren(...destinations.map(destination => {
      const item = document.createElement("span");
      const dot = document.createElement("i");
      dot.className = `status-dot ${["Succeeded", "Committed"].includes(destination.status) ? "ok" : destination.status === "Failed" ? "bad" : ""}`;
      dot.setAttribute("aria-hidden", "true");
      item.append(dot, document.createTextNode(destination.name || destination.type || message("destination")));
      const detail = document.createElement("small");
      detail.textContent = `${localizedStatus(destination.status)} · ${formatBytes(destination.bytesUploaded)}`;
      item.append(detail);
      return item;
    }));
  };

  const updateSchedule = form => {
    const unit = form?.querySelector('[name="unit"]');
    if (!unit) return;
    const current = unit.value;
    form.querySelectorAll("[data-schedule-field]").forEach(field => {
      const kind = field.dataset.scheduleField;
      const visible = kind === "minute" || (kind === "hour" && current !== "Hour") ||
        (kind === "week" && current === "Week") || (kind === "month" && current === "Month");
      field.classList.toggle("hidden", !visible);
      field.querySelectorAll("input,select").forEach(input => input.disabled = !visible);
    });
  };
  document.querySelectorAll("[data-schedule-form]").forEach(form => {
    form.querySelector('[name="unit"]')?.addEventListener("change", () => updateSchedule(form));
    updateSchedule(form);
  });

  const artifactPolicyForm = document.getElementById("backup-policy");
  const artifactMode = artifactPolicyForm?.querySelector('[name="logicalArtifactMode"]');
  const dumpJobs = artifactPolicyForm?.querySelector('[name="logicalDumpJobs"]');
  const policyEncryption = artifactPolicyForm?.querySelector('[name="encryptionEnabled"]');
  const includeGlobals = artifactPolicyForm?.querySelector('[name="includeGlobals"]');
  const includeRolePasswords = artifactPolicyForm?.querySelector('[name="includeRolePasswords"]');
  const backupEngine = artifactPolicyForm?.querySelector('[name="engine"]');
  const automaticBackup = artifactPolicyForm?.querySelector('[name="enabled"]');
  const physicalRepository = artifactPolicyForm?.querySelector('[name="physicalRepositoryProfileId"]');
  const engineState = artifactPolicyForm?.querySelector("[data-engine-state]");
  const activateEngine = artifactPolicyForm?.querySelector("[data-engine-activate]");
  const syncArtifactMode = () => {
    if (!artifactMode || !dumpJobs) return;
    const custom = artifactMode.value === "CustomStream";
    if (custom) dumpJobs.value = "1";
    dumpJobs.readOnly = custom;
    policyEncryption?.setCustomValidity(!custom && policyEncryption.checked ? message("directoryEncryptionUnsupported") : "");
    includeRolePasswords?.setCustomValidity(includeRolePasswords.checked && !includeGlobals?.checked ? message("rolePasswordsRequireGlobals") : "");
  };

  const recoverySection = document.querySelector("[data-recovery-points]");
  const loadRecoveryPoints = async () => {
    if (!recoverySection) return;
    const empty = recoverySection.querySelector("[data-recovery-points-empty]");
    const list = recoverySection.querySelector("[data-recovery-points-list]");
    try {
      const response = await fetch(recoverySection.dataset.url, { credentials: "same-origin", cache: "no-store" });
      if (!response.ok) throw new Error(await problem(response));
      const body = await response.json();
      const points = Array.isArray(body.recoveryPoints) ? body.recoveryPoints : [];
      if (!points.length) { if (empty) empty.textContent = message("recoveryPointsEmpty"); return; }
      if (empty) empty.classList.add("hidden");
      list?.classList.remove("hidden");
      list?.replaceChildren(...points.map(point => {
        const card = document.createElement("article"); card.className = "panel physical-health-card";
        const head = document.createElement("div");
        const status = document.createElement("span");
        status.className = `status-pill ${["RecoverySetValidated", "RestoreDrillPassed"].includes(point.status) ? "success" : "danger"}`;
        status.textContent = point.status;
        const name = document.createElement("strong"); name.textContent = point.name;
        head.append(status, name);
        const coverage = document.createElement("small");
        coverage.textContent = message("recoveryPointsCoverage", point.coveredGroupCount, point.mandatoryGroupCount,
          Math.round(Number(point.ageSeconds) || 0), Math.round(Number(point.rpoSeconds) || 0));
        const nodes = document.createElement("small");
        nodes.textContent = (point.nodes || []).map(node => message("recoveryPointsNode", node.citusGroupId,
          node.backupSetId, node.walCoverageSegment)).join(" · ");
        const reconciliation = document.createElement("small");
        reconciliation.textContent = point.reconciliationDegraded || point.reconciliationReason
          ? `${point.reconciliationDegraded ? "Degraded" : point.status}: ${point.reconciliationReason || "dependency validation pending"}`
          : point.lastReconciledAt ? `Last validated: ${new Date(point.lastReconciledAt).toLocaleString()}` : "Validation pending";
        if (point.reconciliationDegraded || ["Invalid", "Expired"].includes(point.status)) reconciliation.className = "backup-error";
        card.append(head, coverage, nodes, reconciliation); return card;
      }));
    } catch (error) { if (empty) { empty.textContent = error.message; empty.classList.add("backup-error"); } }
  };
  loadRecoveryPoints();
  artifactMode?.addEventListener("change", syncArtifactMode);
  policyEncryption?.addEventListener("change", syncArtifactMode);
  includeGlobals?.addEventListener("change", syncArtifactMode);
  includeRolePasswords?.addEventListener("change", syncArtifactMode);
  const syncBackupEngine = () => {
    const physical = backupEngine?.value === "PhysicalPitr";
    const selected = backupEngine?.selectedOptions[0];
    const effective = selected?.dataset.effective === "true";
    const staged = backupEngine?.value === backupEngine?.dataset.persistedEngine;
    artifactPolicyForm?.querySelectorAll("[data-logical-policy]").forEach(node => node.classList.toggle("hidden", physical));
    artifactPolicyForm?.querySelectorAll("[data-physical-policy]").forEach(node => node.classList.toggle("hidden", !physical));
    if (physicalRepository) {
      physicalRepository.required = physical;
      physicalRepository.setCustomValidity(physical && !physicalRepository.value ? message("physicalRepositoryRequired") : "");
    }
    automaticBackup?.setCustomValidity(!effective && automaticBackup.checked ? message("engineActivationRequired") : "");
    if (engineState) engineState.textContent = effective ? message("engineReady")
      : staged ? message("engineActivateHelp") : message("engineStageHelp");
    activateEngine?.classList.toggle("hidden", effective || !staged || backupEngine?.value === "LogicalPortable");
  };
  backupEngine?.addEventListener("change", syncBackupEngine);
  automaticBackup?.addEventListener("change", syncBackupEngine);
  physicalRepository?.addEventListener("change", syncBackupEngine);
  syncArtifactMode();
  syncBackupEngine();

  const preflightAndActivate = async (feature, clusterId = null) => {
    const base = `/api/admin/recovery-features/${encodeURIComponent(feature)}`;
    const scope = clusterId ? `?clusterId=${encodeURIComponent(clusterId)}` : "";
    const proof = await request(`${base}/preflight${scope}`, "POST");
    await request(`${base}/activate${scope}`, "POST", {
      proofHash: proof.proofHash,
      proofVersion: proof.proofVersion
    });
  };

  activateEngine?.addEventListener("click", async () => {
    const feature = backupEngine?.value;
    const clusterId = activateEngine.dataset.clusterId;
    if (!feature || !clusterId) return;
    setBusy(activateEngine, true, message("engineActivating"));
    try {
      const selected = backupEngine.selectedOptions[0];
      if (selected?.dataset.requiresAgents === "true" && backupEngine.dataset.agentsEffective !== "true")
        await preflightAndActivate("Agents");
      if (selected?.dataset.engineEffective !== "true")
        await preflightAndActivate(feature, clusterId);
      window.location.reload();
    } catch (error) {
      showFeedback(error.message, true);
      setBusy(activateEngine, false);
    }
  });

  document.getElementById("backup-policy")?.addEventListener("submit", async event => {
    event.preventDefault();
    const form = event.currentTarget;
    if (!form.reportValidity()) return;
    const submit = form.querySelector("button[type=submit]");
    const data = new FormData(form);
    const body = {
      enabled: data.has("enabled"), templateId: data.get("templateId") || null, version: Number(data.get("version") || 0),
      interval: Number(data.get("interval")), unit: data.get("unit"), minute: Number(data.get("minute") || 0),
      hour: Number(data.get("hour") || 0), dayOfWeek: data.get("unit") === "Week" ? Number(data.get("dayOfWeek")) : null,
      dayOfMonth: data.get("unit") === "Month" ? Number(data.get("dayOfMonth")) : null, timeZone: data.get("timeZone"),
      retryCount: Number(data.get("retryCount")), retentionDays: Number(data.get("retentionDays")),
      retentionMinimum: Number(data.get("retentionMinimum")), retentionMaximum: Number(data.get("retentionMaximum")),
      encryptionEnabled: data.has("encryptionEnabled"),
      logicalArtifactMode: data.get("logicalArtifactMode"), logicalConsistencyMode: data.get("logicalConsistencyMode"), logicalDumpJobs: Number(data.get("logicalDumpJobs")),
      logicalRestoreJobs: Number(data.get("logicalRestoreJobs")), storageProfileIds: data.getAll("storageProfileIds"),
      notificationProfileIds: data.getAll("notificationProfileIds"), includeGlobals: data.has("includeGlobals"),
      includeRolePasswords: data.has("includeRolePasswords"), engine: data.get("engine"),
      physicalRepositoryProfileId: data.get("physicalRepositoryProfileId") || null,
      scheduledPhysicalBackupType: data.get("scheduledPhysicalBackupType") || "Full",
      sourcePreference: data.get("sourcePreference") || "PrimaryOnly",
      maxConcurrentNodeBackups: Number(data.get("maxConcurrentNodeBackups") || 2),
      maxConcurrentNodeBackupsPerHost: Number(data.get("maxConcurrentNodeBackupsPerHost") || 1),
      perNodeProcessMax: data.get("perNodeProcessMax") ? Number(data.get("perNodeProcessMax")) : null,
      perNodeBandwidthLimitBytesPerSecond: data.get("perNodeBandwidthLimitBytesPerSecond") ? Number(data.get("perNodeBandwidthLimitBytesPerSecond")) : null,
      walArchiveWaitSeconds: Number(data.get("walArchiveWaitSeconds") || 300),
      recoveryPointIntervalMinutes: Number(data.get("recoveryPointIntervalMinutes") || 60)
    };
    if (!body.encryptionEnabled && !window.confirm(message("confirmUnencrypted"))) return;
    setBusy(submit, true, message("saving"));
    try { await request(form.dataset.url, "PUT", body); window.location.reload(); }
    catch (error) { showFeedback(error.message, true); }
    finally { setBusy(submit, false); }
  });

  const backupNow = document.getElementById("backup-now");
  if (backupNow?.dataset.configurationRequired !== "true") backupNow?.addEventListener("click", async () => {
    setBusy(backupNow, true, message("queueing"));
    try { await request(backupNow.dataset.url, "POST"); window.location.reload(); }
    catch (error) { showFeedback(error.message, true); setBusy(backupNow, false); }
  });

  const physicalBackupForm = document.getElementById("physical-backup-form");
  physicalBackupForm?.addEventListener("submit", async event => {
    event.preventDefault();
    if (!physicalBackupForm.reportValidity()) return;
    const data = new FormData(physicalBackupForm);
    const submit = physicalBackupForm.querySelector('button[type="submit"]');
    setBusy(submit, true, message("queueingPhysical"));
    try {
      await request(physicalBackupForm.dataset.url, "POST", {
        physicalBackupType: data.get("physicalBackupType"),
        expectedPolicyVersion: Number(data.get("expectedPolicyVersion"))
      });
      physicalBackupForm.closest("dialog")?.close();
      window.location.reload();
    } catch (error) { showFeedback(error.message, true); setBusy(submit, false); }
  });

  document.querySelectorAll("[data-profile-form]").forEach(form => form.addEventListener("submit", async event => {
    event.preventDefault();
    if (!form.reportValidity()) return;
    const data = new FormData(form);
    let body;
    if (form.dataset.kind === "storage") {
      body = Object.fromEntries(data.entries());
    } else {
      body = Object.fromEntries(data.entries());
      body.smtpPort = Number(body.smtpPort || 587);
      body.smtpUseTls = data.has("smtpUseTls");
      body.emailRecipients = String(data.get("emailRecipients") || "").split(",").map(value => value.trim()).filter(Boolean);
      body.telegramTargets = String(data.get("telegramTargets") || "").split(",").map(value => value.trim()).filter(Boolean).map(value => {
        const [chatId, threadId] = value.split(":");
        return { chatId, threadId: threadId ? Number(threadId) : null };
      });
    }
    const submit = form.querySelector("button[type=submit]");
    setBusy(submit, true, message("saving"));
    try { await request(form.dataset.url, "POST", body); window.location.reload(); }
    catch (error) { showFeedback(error.message, true); setBusy(submit, false); }
  }));

  const syncProfileFields = form => {
    const type = form.querySelector('[name="type"]')?.value;
    form.querySelectorAll("[data-profile-types]").forEach(group => {
      const visible = String(group.dataset.profileTypes).split(",").includes(type);
      group.classList.toggle("hidden", !visible);
      group.querySelectorAll("input,select,textarea").forEach(input => { input.disabled = !visible; });
    });
  };
  document.querySelectorAll("[data-profile-form]").forEach(form => {
    form.querySelector('[name="type"]')?.addEventListener("change", () => syncProfileFields(form));
    syncProfileFields(form);
  });

  const templateForm = document.getElementById("backup-template-form");
  const templateTitle = document.querySelector("[data-template-form-title]");
  let templateItems = [];
  try { templateItems = JSON.parse(document.getElementById("backup-template-data")?.textContent || "[]"); } catch { /* No templates. */ }
  const templateById = id => templateItems.find(item => item.id === id);
  const setFormValue = (form, name, value) => {
    const input = form?.elements.namedItem(name);
    if (input && "value" in input) input.value = value ?? "";
  };
  const setProfileChecks = (form, name, values) => {
    const selected = new Set((values || []).map(String));
    form?.querySelectorAll(`[name="${name}"]`).forEach(input => { input.checked = selected.has(input.value); });
  };
  const fillTemplateFields = (form, item) => {
    ["name", "unit", "interval", "minute", "hour", "dayOfWeek", "dayOfMonth", "timeZone", "retryCount",
      "retentionDays", "retentionMinimum", "retentionMaximum"].forEach(name => setFormValue(form, name, item[name]));
    const encryption = form?.elements.namedItem("encryptionEnabled");
    if (encryption) encryption.checked = Boolean(item.encryptionEnabled);
    setProfileChecks(form, "storageProfileIds", item.storageProfileIds);
    setProfileChecks(form, "notificationProfileIds", item.notificationProfileIds);
    syncTimeZoneOffset(form?.elements.namedItem("timeZone"));
    updateSchedule(form);
  };
  const resetTemplateForm = () => {
    if (!templateForm) return;
    templateForm.reset();
    applyBrowserTimeZone(templateForm.elements.namedItem("timeZone"));
    setFormValue(templateForm, "templateId", "");
    if (templateTitle) templateTitle.textContent = templateTitle.dataset.newLabel;
    const submit = templateForm.querySelector('button[type="submit"]');
    if (submit) (submit.querySelector("span") || submit).textContent = submit.dataset.createLabel;
    setProfileChecks(templateForm, "storageProfileIds", templateForm.dataset.defaultStorageId ? [templateForm.dataset.defaultStorageId] : []);
    setProfileChecks(templateForm, "notificationProfileIds", []);
    updateSchedule(templateForm);
  };
  document.querySelectorAll("[data-template-edit]").forEach(button => button.addEventListener("click", () => {
    const item = templateById(button.dataset.templateEdit);
    if (!item || !templateForm) return;
    resetTemplateForm();
    setFormValue(templateForm, "templateId", item.id);
    fillTemplateFields(templateForm, item);
    if (templateTitle) templateTitle.textContent = templateTitle.dataset.editLabel.replace("{0}", item.name);
    const submit = templateForm.querySelector('button[type="submit"]');
    if (submit) (submit.querySelector("span") || submit).textContent = submit.dataset.updateLabel;
    templateForm.scrollIntoView({ block: "start" });
    templateForm.elements.namedItem("name")?.focus();
  }));
  document.querySelector("[data-template-new]")?.addEventListener("click", () => {
    resetTemplateForm();
    templateForm?.elements.namedItem("name")?.focus();
  });
  document.querySelectorAll("[data-template-delete]").forEach(button => button.addEventListener("click", async () => {
    const item = templateById(button.dataset.templateDelete);
    if (!window.confirm(message("confirmDeleteTemplate", item?.name || ""))) return;
    setBusy(button, true, message("deleting"));
    try { await request(button.dataset.url, "DELETE"); window.location.reload(); }
    catch (error) { showFeedback(error.message, true); setBusy(button, false); }
  }));
  templateForm?.addEventListener("submit", async event => {
    event.preventDefault();
    if (!templateForm.reportValidity()) return;
    const data = new FormData(templateForm);
    const id = data.get("templateId");
    const body = {
      name: data.get("name"), unit: data.get("unit"), interval: Number(data.get("interval")),
      minute: Number(data.get("minute") || 0), hour: Number(data.get("hour") || 0),
      dayOfWeek: Number(data.get("dayOfWeek") || 0), dayOfMonth: Number(data.get("dayOfMonth") || 1),
      timeZone: data.get("timeZone"), retryCount: Number(data.get("retryCount")),
      retentionDays: Number(data.get("retentionDays")), retentionMinimum: Number(data.get("retentionMinimum")),
      retentionMaximum: Number(data.get("retentionMaximum")), encryptionEnabled: data.has("encryptionEnabled"),
      storageProfileIds: data.getAll("storageProfileIds"), notificationProfileIds: data.getAll("notificationProfileIds")
    };
    if (!body.encryptionEnabled && !window.confirm(message("confirmUnencrypted"))) return;
    const submit = templateForm.querySelector('button[type="submit"]');
    setBusy(submit, true, message("saving"));
    try { await request(`${templateForm.dataset.url}${id ? `/${id}` : ""}`, id ? "PUT" : "POST", body); window.location.reload(); }
    catch (error) { showFeedback(error.message, true); setBusy(submit, false); }
  });

  const policyForm = document.getElementById("backup-policy");
  policyForm?.elements.namedItem("templateId")?.addEventListener("change", event => {
    const item = templateById(event.currentTarget.value);
    if (!item) return;
    fillTemplateFields(policyForm, item);
  });

  document.querySelectorAll("[data-profile-test]").forEach(button => button.addEventListener("click", async () => {
    setBusy(button, true, message("testing"));
    try { await request(button.dataset.profileTest, "POST"); showFeedback(message("profileTestSucceeded")); }
    catch (error) { showFeedback(error.message, true); }
    finally { setBusy(button, false); }
  }));

  const restoreDialog = document.getElementById("restore-dialog");
  const restoreForm = document.getElementById("restore-form");
  const recoveryDialog = document.getElementById("resolve-restore-recovery-dialog");
  const recoveryForm = document.getElementById("resolve-restore-recovery-form");
  const targetKind = document.getElementById("targetKind");
  const syncRestoreTarget = () => {
    if (!targetKind) return;
    const option = targetKind.selectedOptions[0];
    const external = targetKind.value === "external";
    const same = option?.dataset.sameTarget === "true";
    document.querySelector("[data-external-target]")?.classList.toggle("hidden", !external);
    document.querySelector("[data-same-target-panel]")?.classList.toggle("hidden", !same);
    document.querySelectorAll("[data-external-target] input,[data-external-target] select").forEach(input => input.required = external && ["host", "port", "database"].includes(input.name));
    const restoreGlobals = restoreForm?.elements.namedItem("restoreGlobals");
    if (restoreGlobals) { restoreGlobals.disabled = same; if (same) restoreGlobals.checked = false; }
    const conflict = restoreForm?.elements.namedItem("globalsConflictPolicy");
    if (conflict) conflict.disabled = same || !restoreGlobals?.checked;
  };
  targetKind?.addEventListener("change", syncRestoreTarget);
  restoreForm?.elements.namedItem("restoreGlobals")?.addEventListener("change", syncRestoreTarget);
  document.querySelectorAll("[data-dialog-open]").forEach(button => button.addEventListener("click", () => {
    const dialog = document.getElementById(button.dataset.dialogOpen);
    if (!dialog) return;
    dialog.showModal();
    window.setTimeout(() => (dialog.querySelector("input:not([disabled]),select:not([disabled])") || dialog.querySelector("button"))?.focus(), 0);
  }));
  document.querySelectorAll("[data-dialog-close]").forEach(button => button.addEventListener("click", () => button.closest("dialog")?.close()));
  document.querySelectorAll("dialog.backup-dialog").forEach(dialog => dialog.addEventListener("click", event => { if (event.target === dialog) dialog.close(); }));

  document.querySelectorAll("[data-resolve-restore-recovery]").forEach(button => button.addEventListener("click", () => {
    if (!recoveryDialog || !recoveryForm) return;
    recoveryForm.reset();
    recoveryForm.elements.url.value = button.dataset.url;
    recoveryForm.dataset.restoreId = button.dataset.restoreId;
    recoveryDialog.querySelector("[data-recovery-id]").textContent = button.dataset.restoreId;
    recoveryDialog.showModal();
    recoveryForm.elements.manualRecoveryCompleted.focus();
  }));

  recoveryForm?.addEventListener("submit", async event => {
    event.preventDefault();
    if (!recoveryForm.reportValidity()) return;
    const data = new FormData(recoveryForm);
    if (data.get("typedConfirmation") !== recoveryForm.dataset.restoreId) {
      showFeedback(message("recoveryConfirmationMismatch"), true);
      recoveryForm.elements.typedConfirmation.focus();
      return;
    }
    const submit = recoveryForm.querySelector("button[type=submit]");
    setBusy(submit, true, message("resolvingRecovery"));
    try {
      await request(data.get("url"), "POST", {
        manualRecoveryCompleted: data.has("manualRecoveryCompleted"),
        typedConfirmation: data.get("typedConfirmation"),
        resolutionNote: data.get("resolutionNote")
      });
      recoveryDialog.close();
      window.location.reload();
    } catch (error) { showFeedback(error.message, true); setBusy(submit, false); }
  });

  const physicalRepositoryForm = document.getElementById("physical-repository-form");
  const physicalRepositoryData = id => {
    const node = document.querySelector(`[data-physical-repository="${CSS.escape(id)}"]`);
    if (!node) return null;
    try { return JSON.parse(node.dataset.profile); } catch { return null; }
  };
  const physicalValue = (profile, name) => profile?.[name] ?? profile?.[name[0].toUpperCase() + name.slice(1)];
  const physicalManagementMode = value => ({ 0: "ExternalRetention", 1: "ManagerControlled" })[value] ?? value;
  const resetPhysicalRepositoryForm = () => {
    if (!physicalRepositoryForm) return;
    physicalRepositoryForm.reset();
    physicalRepositoryForm.elements.id.value = "";
    physicalRepositoryForm.elements.version.value = "0";
    physicalRepositoryForm.elements.provider.value = "PgBackRest";
    physicalRepositoryForm.elements.stanzaNamingRule.value = "citus-{clusterId}-{role}-{groupId}";
    physicalRepositoryForm.elements.requiredEncryption.checked = true;
  };
  document.querySelectorAll("[data-physical-repository-edit]").forEach(button => button.addEventListener("click", () => {
    const profile = physicalRepositoryData(button.dataset.physicalRepositoryEdit);
    if (!physicalRepositoryForm || !profile) return;
    for (const field of ["id", "name", "provider", "repositoryId", "stanzaNamingRule", "managementMode", "minimumProviderVersion", "version"]) {
      const value = physicalValue(profile, field);
      physicalRepositoryForm.elements[field].value = field === "managementMode"
        ? physicalManagementMode(value) ?? ""
        : value ?? "";
    }
    physicalRepositoryForm.elements.requiredEncryption.checked = Boolean(physicalValue(profile, "requiredEncryption"));
    physicalRepositoryForm.elements.isEnabled.checked = Boolean(physicalValue(profile, "isEnabled"));
    physicalRepositoryForm.elements.name.focus();
  }));
  document.querySelector("[data-physical-repository-new]")?.addEventListener("click", () => {
    resetPhysicalRepositoryForm();
    physicalRepositoryForm?.elements.name.focus();
  });
  physicalRepositoryForm?.addEventListener("submit", async event => {
    event.preventDefault();
    if (!physicalRepositoryForm.reportValidity()) return;
    const data = new FormData(physicalRepositoryForm);
    const id = data.get("id");
    const body = {
      name: data.get("name"), provider: "PgBackRest", repositoryId: data.get("repositoryId"),
      stanzaNamingRule: data.get("stanzaNamingRule"), managementMode: data.get("managementMode"),
      minimumProviderVersion: data.get("minimumProviderVersion") || null,
      requiredEncryption: data.has("requiredEncryption"), isEnabled: data.has("isEnabled"),
      version: Number(data.get("version") || 0)
    };
    const submit = physicalRepositoryForm.querySelector('button[type="submit"]');
    setBusy(submit, true, message("saving"));
    try { await request(`${physicalRepositoryForm.dataset.url}${id ? `/${id}` : ""}`, id ? "PUT" : "POST", body); window.location.reload(); }
    catch (error) { showFeedback(error.message, true); setBusy(submit, false); }
  });
  document.querySelectorAll("[data-physical-repository-delete]").forEach(button => button.addEventListener("click", async () => {
    const profile = physicalRepositoryData(button.dataset.physicalRepositoryDelete);
    const name = physicalValue(profile, "name") || "";
    if (!window.confirm(message("confirmDeletePhysicalRepository", name))) return;
    setBusy(button, true, message("deleting"));
    try { await request(button.dataset.url, "DELETE"); window.location.reload(); }
    catch (error) { showFeedback(error.message, true); setBusy(button, false); }
  }));

  document.addEventListener("click", async event => {
    const button = event.target.closest("[data-backup-action]");
    if (!button) return;
    const action = button.dataset.backupAction;
    if (action === "restore") {
      restoreForm.reset();
      restoreForm.elements.backupRunId.value = button.dataset.backupId;
      const confirmation = restoreForm.querySelector("[data-confirmation-value]");
      if (confirmation) confirmation.textContent = `${restoreForm.dataset.sourceDatabase} ${button.dataset.backupId}`;
      syncRestoreTarget();
      restoreDialog.showModal();
      targetKind.focus();
      return;
    }
    if (action === "cancel" && !window.confirm(message("confirmCancel"))) return;
    if (action === "delete" && !window.confirm(message("confirmDelete"))) return;
    setBusy(button, true, action === "pin" ? message("saving") : action === "delete" ? message("deleting") : message("cancelling"));
    try {
      const body = action === "pin" ? { pinned: button.dataset.pinned !== "true" } : {};
      await request(button.dataset.url, action === "pin" ? "PUT" : action === "delete" ? "DELETE" : "POST", body);
      window.location.reload();
    } catch (error) { showFeedback(error.message, true); setBusy(button, false); }
  });

  document.querySelectorAll("[data-traffic-release]").forEach(button => button.addEventListener("click", async () => {
    if (!window.confirm("Prepare an explicit traffic release challenge for this isolated target?")) return;
    setBusy(button, true, "Preparing");
    try {
      const base = `/api/clusters/${button.dataset.targetClusterId}/physical-restore-runs/${button.dataset.restoreId}/traffic-release`;
      const prepared = await request(`${base}/prepare`, "POST", { mode: "Adapter" });
      const typed = window.prompt(`Type exactly to release traffic:\n${prepared.confirmationPhrase}`);
      if (typed !== prepared.confirmationPhrase) { showFeedback("Traffic release confirmation did not match.", true); setBusy(button, false); return; }
      await request(`${base}/confirm`, "POST", { challenge: prepared.challenge, mode: "Adapter", manualConfirmation: typed });
      window.location.reload();
    } catch (error) { showFeedback(error.message, true); setBusy(button, false); }
  }));

  restoreForm?.addEventListener("submit", async event => {
    event.preventDefault();
    if (!restoreForm.reportValidity()) return;
    const data = new FormData(restoreForm);
    const selected = targetKind.selectedOptions[0];
    const same = selected?.dataset.sameTarget === "true";
    if (same && !data.has("maintenanceAcknowledged")) { showFeedback(message("confirmMaintenance"), true); return; }
    const expectedConfirmation = `${restoreForm.dataset.sourceDatabase} ${data.get("backupRunId")}`;
    if (same && data.get("typedConfirmation") !== expectedConfirmation) { showFeedback(message("typeExactly", expectedConfirmation), true); return; }
    const body = {
      targetClusterId: targetKind.value !== "external" ? targetKind.value : null,
      host: targetKind.value === "external" ? data.get("host") : null, port: targetKind.value === "external" ? Number(data.get("port")) : null,
      database: targetKind.value === "external" ? data.get("database") : null, username: targetKind.value === "external" ? data.get("username") : null,
      password: targetKind.value === "external" ? data.get("password") : null, sslMode: targetKind.value === "external" ? data.get("sslMode") : null,
      maintenanceAcknowledged: data.has("maintenanceAcknowledged"), typedConfirmation: data.get("typedConfirmation") || null,
      restoreGlobals: data.has("restoreGlobals"), globalsConflictPolicy: data.get("globalsConflictPolicy") || "SkipGlobals"
    };
    const submit = restoreForm.querySelector("button[type=submit]");
    setBusy(submit, true, message("validating"));
    try { await request(`/api/backup-runs/${data.get("backupRunId")}/restores`, "POST", body); restoreDialog.close(); window.location.reload(); }
    catch (error) { showFeedback(error.message, true); setBusy(submit, false); }
  });

  const pollRow = async row => {
    try {
      const response = await fetch(row.dataset.progressUrl, { credentials: "same-origin", cache: "no-store" });
      if (!response.ok) return;
      const progress = await response.json();
      const status = row.querySelector('[data-field="status"]');
      if (status) { status.textContent = localizedStatus(progress.status); status.dataset.status = progress.status; status.className = `status-pill ${statusClass(progress.status)}`; }
      updateText(row, "phase", localizedPhase(progress.phase));
      if (progress.engine === "PhysicalPitr") {
        const nodes = progress.physicalNodes || [];
        const completed = nodes.filter(node => node.status === "Succeeded").length;
        updateText(row, "physical-progress", message("physicalGroups", completed, nodes.length));
        const container = row.querySelector('[data-field="physical-nodes"]');
        if (container) {
          container.textContent = "";
          nodes.slice(0, 5).forEach(node => {
            const item = document.createElement("span");
            const dot = document.createElement("i");
            dot.className = `status-dot ${node.status === "Succeeded" ? "ok" : node.status === "Failed" ? "bad" : ""}`;
            dot.setAttribute("aria-hidden", "true");
            item.append(dot, document.createTextNode(message("physicalGroup", node.citusGroupId)));
            const detail = document.createElement("small");
            detail.textContent = `${localizedStatus(node.status)} · ${node.sourceRole} · ${message("attempt", node.attempt)}`;
            item.append(detail);
            container.append(item);
          });
          if (nodes.length > 5) {
            const more = document.createElement("small");
            more.textContent = message("physicalMoreGroups", nodes.length - 5);
            container.append(more);
          }
        }
      }
      if (progress.engine === "CoordinatedSnapshot") {
        updateText(row, "snapshot-progress", message("physicalGroups", progress.completedMandatoryGroupCount || 0, progress.mandatoryGroupCount || 0));
        updateText(row, "snapshot-coverage", `${progress.snapshotCoveragePercent || 0}%`);
      }
      updateText(row, "bytes", formatBytes(progress.bytesProcessed));
      updateText(row, "estimate", progress.sourceBytesEstimate == null ? message("rawEstimateUnavailable") : message("rawEstimate", formatBytes(progress.sourceBytesEstimate)));
      updateText(row, "artifact", progress.artifactBytes == null ? message("archivePending") : message("archive", formatBytes(progress.artifactBytes)));
      updateText(row, "throughput", progress.bytesPerSecond ? `${formatBytes(progress.bytesPerSecond)}/s` : message("waitingByteStream"));
      const objectValue = progress.objectsTotal == null ? (progress.objectsCompleted || 0) : `${progress.objectsCompleted || 0}/${progress.objectsTotal}`;
      updateText(row, "objects", message("objects", objectValue));
      updateText(row, "retry", progress.retryAt ? message("retry", new Date(progress.retryAt).toLocaleString()) : "");
      const error = row.querySelector('[data-field="error"]');
      if (error) { error.textContent = progress.safeError || ""; error.classList.toggle("hidden", !progress.safeError); }
      renderDestinations(row, progress.destinations);
      if (live) live.textContent = message("processed", localizedPhase(progress.phase), formatBytes(progress.bytesProcessed));
      if (terminal.has(progress.status)) window.setTimeout(() => window.location.reload(), 750);
    } catch { /* A transient poll failure must not overwrite durable server state. */ }
  };
  const poll = () => document.querySelectorAll("[data-progress-url]").forEach(row => {
    const statusNode = row.querySelector('[data-field="status"]');
    const status = statusNode?.dataset.status || statusNode?.textContent.trim();
    if (!terminal.has(status)) pollRow(row);
  });
  if (document.querySelector("[data-progress-url]")) { poll(); window.setInterval(poll, 5000); }
})();
