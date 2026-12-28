const assert = require("node:assert/strict");
const test = require("node:test");

const { loadMod, withFakeDom } = require("./fleet-test-harness.js");

test("Studio edits CI and local policy independently and only saves changed fields", async () => {
  const { createStudioDrawer } = await loadMod("studio-drawer.js");
  const { DEFAULT_VIEW_V2 } = await loadMod("store.js");
  await withFakeDom(async (doc) => {
    const host = doc.body.appendChild(doc.createElement("div"));
    const sent = [];
    const studio = createStudioDrawer(host, {
      onSaveServer: async (_ui, patch) => {
        sent.push(patch);
        return { policySaved: true };
      },
    });
    studio.open(DEFAULT_VIEW_V2);
    studio.setPolicy(
      {
        ciAutomation: {
          rotateThresholdPercent: 90,
          sevenDayThresholdPercent: 93,
          webhookConfigured: true,
        },
        localAutomation: { fiveHourThresholdPercent: 81, cooldownMinutes: 9 },
      },
      { fromServer: true },
    );
    const input = (id, value) => {
      const field = doc.getElementById(id);
      field.value = String(value);
      field.dispatch("input");
    };
    const byLabel = (label) => host.findAll((n) => n.getAttribute("aria-label") === label)[0];
    assert.equal(doc.getElementById("studio-ci-five-hour").value, "90");
    assert.equal(doc.getElementById("studio-ci-seven-day").value, "93");
    assert.equal(doc.getElementById("studio-local-five-hour").value, "81");
    assert.equal(doc.getElementById("studio-local-cooldown").value, "9");
    assert.equal(byLabel("Auto-switch local sides").getAttribute("aria-checked"), "false");

    input("studio-ci-threshold", 94);
    assert.equal(doc.getElementById("studio-ci-five-hour").value, "94");
    assert.equal(doc.getElementById("studio-ci-seven-day").value, "93");
    byLabel("Use CI default for 7-day threshold").dispatch("click");
    input("studio-ci-five-hour", 85);
    input("studio-local-five-hour", 86);
    byLabel("Auto-switch local sides").dispatch("click");
    byLabel("Allow CI overlap fallback").dispatch("click");
    byLabel("Use statusline for CI failover").dispatch("click");
    assert.equal(doc.getElementById("studio-ci-seven-day").value, "94");
    const preview = JSON.parse(
      host.findAll((n) => n.className === "studio-json-pre")[0].textContent,
    );
    assert.equal(preview.ciAutomation.webhookConfigured, true);
    assert.equal(Object.hasOwn(preview.ciAutomation, "webhookUrl"), false);
    assert.equal(preview.localAutomation.cooldownMinutes, 9);
    assert.equal(preview.localAutomation.enabled, true);
    assert.equal(preview.ciAutomation.localAutomation, undefined);
    host.findAll((n) => n.dataset.actionKey === "settings:save")[0].dispatch("click");
    input("studio-local-cooldown", 12);
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual(sent, [
      {
        rotateThresholdPercent: 94,
        fiveHourThresholdPercent: 85,
        sevenDayThresholdPercent: null,
        allowOverlapFallback: true,
        statuslineFailoverEnabled: true,
        localAutomation: { enabled: true, fiveHourThresholdPercent: 86 },
      },
    ]);
    assert.deepEqual(studio.getPolicyPatch(), { localAutomation: { cooldownMinutes: 12 } });
    studio.destroy();
  });
});

test("Studio adapts legacy settings and redacts webhook URLs before hydration", async () => {
  const { attachStudioApi } = await loadMod("studio-api.js");
  const { parseAutomationPolicy } = await loadMod("store.js");
  const api = attachStudioApi({
    send: async () => ({
      ok: true,
      status: 200,
      body: { rotateThresholdPercent: 88, webhookUrl: "https://hooks.example.test/private" },
    }),
  });
  const { data } = await api.fetchAutomationSettings();
  assert.equal(data.webhookConfigured, true);
  assert.equal(Object.hasOwn(data, "webhookUrl"), false);
  const policy = parseAutomationPolicy(data);
  assert.equal(policy.rotateThresholdPercent, 88);
  assert.equal(policy.localAutomation.enabled, false);
  assert.equal(policy.localAutomation.includeRemotePeers, false);
  assert.equal(policy.statuslineFailoverEnabled, false);
  assert.equal(policy.localAutomation.allowMcpPolicyUpdates, false);
  assert.equal(policy.localAutomation.allowMcpLocalSwitch, false);
  assert.equal(policy.activeRefreshEnabled, false);
  assert.equal(policy.allowOverlapFallback, false);
  assert.equal(policy.fiveHourThresholdPercent, null);
});

test("CI previews and threshold explainers describe both override windows", async () => {
  const { buildSmartRotateConfirmBody } = await loadMod("ui/usage-alerts.js");
  const { buildThresholdsExplainer } = await loadMod("ui/explainer.js");
  const policy = { fiveHourThresholdPercent: 83, sevenDayThresholdPercent: 92 };
  const message = buildSmartRotateConfirmBody({
    count: 1,
    policy,
    targetAccount: "new@example.test",
  });
  assert.match(message, /83%.*5-hour.*92%.*7-day/);
  await withFakeDom(async () => {
    assert.match(buildThresholdsExplainer(policy).collectText(), /83%.*5-hour.*92%.*7-day/);
  });
});
