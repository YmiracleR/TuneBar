import { readFile } from "node:fs/promises";
import { describe, expect, it } from "vitest";
import { JSDOM } from "./helpers/localized-dom.js";

const settingsRoot = new URL("../../TaskbarLyrics.App/Web/Settings/", import.meta.url);
const readSettingAsset = name => readFile(new URL(name, settingsRoot), "utf8");

async function openSettings(useSettings) {
  const html = await readSettingAsset("settings.html");
  const dom = new JSDOM(html, { pretendToBeVisual: true });
  const { window } = dom;
  const messages = [];
  const errors = [];
  window.addEventListener("error", event => {
    errors.push(event.error);
    event.preventDefault();
  });
  window.matchMedia = () => ({ matches: true, addEventListener() {} });
  window.taskbarLyricsInitialPage = "displayArea";
  window.chrome = { webview: { postMessage: data => messages.push(JSON.parse(data)) } };

  try {
    const scripts = [...window.document.querySelectorAll("script[src]")].map(script => script.getAttribute("src"));
    for (const script of await Promise.all(scripts.map(readSettingAsset))) window.eval(script);
    const settings = {
      enableControlPanel: true, showCover: true, controlPanelTriggerMethod: "Click",
      controlPanelTriggerCover: true, controlPanelTriggerLyrics: false, windowWidth: 420
    };
    const loadSavedSettings = () => window.settingsApp.receive({ version: 1, type: "settingsState", payload: { settings } });
    loadSavedSettings();

    const control = (key, value) => window.document.querySelector(
      `[data-setting="${key}"]${value ? `[value="${value}"]` : ""}`);
    function clickSetting(key, expectedValue) {
      const input = control(key, typeof expectedValue === "string" ? expectedValue : undefined);
      const before = messages.length;
      input.closest("label").click();
      const update = { version: 1, type: "update", payload: { key, value: expectedValue } };
      expect(messages.slice(before)).toEqual([update]);
      settings[key] = update.payload.value;
      loadSavedSettings();
    }

    useSettings({ control, clickSetting, messages, window });
    expect(errors).toEqual([]);
  } finally {
    window.close();
  }
}

describe("playback panel settings in the current settings page", () => {
  it("sends on and off changes and keeps the trigger choices when re-enabled", () => openSettings(({ control, clickSetting }) => {
    clickSetting("controlPanelTriggerMethod", "Hover");
    clickSetting("enableControlPanel", false);
    expect(control("enableControlPanel").checked).toBe(false);
    expect(control("controlPanelTriggerMethod", "Hover").disabled).toBe(true);
    expect(control("controlPanelTriggerCover").disabled).toBe(true);
    expect(control("controlPanelTriggerLyrics").disabled).toBe(true);

    clickSetting("enableControlPanel", true);
    expect(control("controlPanelTriggerMethod", "Hover").checked).toBe(true);
    expect(control("controlPanelTriggerCover").checked).toBe(true);
    expect(control("controlPanelTriggerLyrics").disabled).toBe(false);
  }));

  it("sends both trigger methods and allows switching between the cover and lyrics", () => openSettings(({ control, clickSetting, messages }) => {
    clickSetting("controlPanelTriggerMethod", "Hover");
    expect(control("controlPanelTriggerMethod", "Hover").checked).toBe(true);
    clickSetting("controlPanelTriggerMethod", "Click");
    expect(control("controlPanelTriggerMethod", "Click").checked).toBe(true);

    clickSetting("controlPanelTriggerLyrics", true);
    clickSetting("controlPanelTriggerCover", false);
    expect(control("controlPanelTriggerCover").checked).toBe(false);
    expect(control("controlPanelTriggerLyrics").checked).toBe(true);

    const before = messages.length;
    control("controlPanelTriggerLyrics").closest("label").click();
    expect(messages).toHaveLength(before);
    expect(control("controlPanelTriggerLyrics").checked).toBe(true);

    clickSetting("controlPanelTriggerCover", true);
    clickSetting("controlPanelTriggerLyrics", false);
    expect(control("controlPanelTriggerLyrics").checked).toBe(false);
  }));
});

describe("lyrics layout settings", () => {
  it("keeps only the taskbar length control and commits values within 400–1000 px", () => openSettings(({ window, messages }) => {
    const { document } = window;
    expect(document.querySelector('[data-display-group="appearance"]')).toBeNull();
    for (const key of ["showBackground", "showBorder", "backgroundOpacity", "coverGap"]) {
      expect(document.querySelector(`[data-setting="${key}"]`)).toBeNull();
    }

    const length = document.querySelector('#embeddedWindowWidth');
    expect(length.closest('[data-display-group]').dataset.displayGroup).toBe("lyrics");
    for (const control of document.querySelectorAll('[data-setting="windowWidth"]')) {
      expect(control.min).toBe("400");
      expect(control.max).toBe("1000");
    }

    length.value = "280";
    length.dispatchEvent(new window.Event("change", { bubbles: true }));
    expect(messages.at(-1).payload).toEqual({ key: "windowWidth", value: 400 });
    expect(length.value).toBe("400");
    length.value = "1200";
    length.dispatchEvent(new window.Event("change", { bubbles: true }));
    expect(messages.at(-1).payload).toEqual({ key: "windowWidth", value: 1000 });
    expect(length.value).toBe("1000");
  }));
});
