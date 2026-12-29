import { readFile } from "node:fs/promises";
import { describe, expect, it } from "vitest";
import { JSDOM } from "./helpers/localized-dom.js";

const settingsRoot = new URL("../../TuneBar.App/Web/Settings/", import.meta.url);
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
      controlPanelTriggerCover: true, controlPanelTriggerLyrics: false, windowWidth: 420,
      enableQQMusic: true, enableNetease: true, enableKugou: true, enableSpotify: true, enableFoobar2000: true,
      enableDouyin: true,
      sourceRecognitionOrder: ["QQMusic", "Netease", "Kugou", "Spotify", "AppleMusic", "SodaMusic", "Foobar2000", "Browser"],
      quickPlayerSources: ["QQMusic", "Netease", "Kugou"]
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

    useSettings({ control, clickSetting, messages, window, settings, loadSavedSettings });
    expect(errors).toEqual([]);
  } finally {
    window.close();
  }
}

describe("settings page navigation", () => {
  it("keeps every page and its controls inside the settings workspace", () => openSettings(({ window }) => {
    const { document } = window;
    const workspace = document.querySelector("#appShell > .workspace");
    const pages = workspace.querySelector(".page-stack");
    const sections = {
      sources: "#sourceGrid",
      lyrics: "#playbackPrimaryModes",
      displayArea: "#displayMonitorList",
      general: "#generalHeading",
      about: "#aboutHeading"
    };

    for (const [pageId, content] of Object.entries(sections)) {
      const button = document.querySelector(`[data-nav="${pageId}"]`);
      button.click();
      const page = pages.querySelector(`:scope > [data-page="${pageId}"].active`);
      expect(page, pageId).not.toBeNull();
      expect(page.querySelector(`:scope > .page-inner ${content}`), content).not.toBeNull();
      expect(page.hasAttribute("inert")).toBe(false);
      expect(button.getAttribute("aria-current")).toBe("page");
      expect(pages.querySelectorAll(":scope > .page.active")).toHaveLength(1);
    }
  }));
});

describe("playback panel settings in the current settings page", () => {
  it("edits and reloads three distinct quick playback sources", () => openSettings(({ window, messages, settings, loadSavedSettings }) => {
    const slots = () => [...window.document.querySelectorAll("[data-quick-player-slot]")];
    const values = () => slots().map(select => select.value);
    const change = (slot, value) => {
      const select = slots()[slot];
      select.value = value;
      select.dispatchEvent(new window.Event("change", { bubbles: true }));
    };
    expect(values()).toEqual(["QQMusic", "Netease", "Kugou"]);
    const cards = () => [...window.document.querySelectorAll("[data-player-card]")].map(card => card.dataset.playerCard);
    expect(cards()).toEqual(["qqmusic", "netease", "kugou", "applemusic", "sodamusic", "douyin", "browser"]);
    settings.customPlayerSources = [{ sourceAppUserModelId: "Spotify.exe", displayName: "Spotify", enabled: true }];
    loadSavedSettings();
    expect(cards()).toContain("custom-Spotify.exe");
    change(2, "Spotify.exe");
    change(0, "Netease");
    const expected = ["Netease", "QQMusic", "Spotify.exe"];
    expect(values()).toEqual(expected);
    expect(messages.at(-1).payload).toEqual({ key: "quickPlayerSources", value: expected });
    settings.quickPlayerSources = expected;
    loadSavedSettings();
    expect(values()).toEqual(expected);
  }));

  it("shows Douyin as a built-in source with its installed icon and recognition setting", () => openSettings(({ window, settings, messages, loadSavedSettings }) => {
    const { document } = window;
    const logo = "data:image/png;base64,iVBORw0KGgo=";
    settings.douyinIconDataUrl = logo;
    loadSavedSettings();

    const card = document.querySelector('[data-player-card="douyin"]');
    expect(card.classList.contains("enabled")).toBe(true);
    expect(card.querySelector("img").getAttribute("src")).toBe(logo);
    expect(document.querySelector('[data-quick-player-slot] option[value="Douyin"]')).not.toBeNull();

    document.querySelector("#playerSettingsDialog").showModal = function () { this.setAttribute("open", ""); };
    card.querySelector("[data-player-settings]").click();
    expect(document.querySelector("#removePlayerSourceButton").hidden).toBe(true);
    const toggle = document.querySelector("#playerRecognitionToggle");
    toggle.checked = false;
    toggle.dispatchEvent(new window.Event("change", { bubbles: true }));
    expect(messages.at(-1).payload).toEqual({ key: "enableDouyin", value: false });
  }));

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

  it("bounds and resets each material setting independently", () => openSettings(({ window, messages }) => {
    const { document } = window;
    expect(document.querySelector('[data-setting="embeddedPanelBrightness"]')).toBeNull();
    const values = [
      ["embeddedPanelTintOpacity", "0", 0.1, "10", 0.65, "65"],
      ["embeddedPanelBlurAmount", "90", 64, "64", 24, "24"],
      ["embeddedPanelCornerRadius", "40", 32, "32", 12, "12"]
    ];
    for (const [key, input, bounded, displayed] of values) {
      const number = document.getElementById(key);
      number.value = input;
      number.dispatchEvent(new window.Event("change", { bubbles: true }));
      expect(messages.at(-1).payload).toEqual({ key, value: bounded });
      expect(number.value).toBe(displayed);
    }
    for (const [key, , , , defaultValue, displayedDefault] of values) {
      const before = messages.length;
      document.querySelector(`[data-reset-panel-material="${key}"]`).click();
      expect(messages.slice(before).map(message => message.payload)).toEqual([{ key, value: defaultValue }]);
      expect(document.getElementById(key).value).toBe(displayedDefault);
    }
  }));

  it("switches between white and black and resets only the color", () => openSettings(({ control, window, messages, settings, loadSavedSettings }) => {
    const key = "useBlackPanelBackground";
    const white = control(key, "false");
    const black = control(key, "true");
    expect(white.checked).toBe(true);

    black.closest("label").click();
    expect(black.checked).toBe(true);
    expect(messages.at(-1).payload).toEqual({ key, value: true });
    Object.assign(settings, { [key]: true, embeddedPanelTintOpacity: 0.8, embeddedPanelCornerRadius: 20, embeddedPanelBlurAmount: 40 });
    loadSavedSettings();
    expect(black.checked).toBe(true);

    const before = messages.length;
    window.document.querySelector(`[data-reset-panel-material="${key}"]`).click();
    expect(messages.slice(before).map(message => message.payload)).toEqual([{ key, value: false }]);
    expect(white.checked).toBe(true);
    expect(window.document.getElementById("embeddedPanelTintOpacity").value).toBe("80");
    expect(window.document.getElementById("embeddedPanelCornerRadius").value).toBe("20");
    expect(window.document.getElementById("embeddedPanelBlurAmount").value).toBe("40");
  }));
});

describe("lyrics layout settings", () => {
  it("makes the progress color available only for the rounded cover", () => openSettings(({ control, window, messages, settings, loadSavedSettings }) => {
    const color = control("coverProgressColor");
    const rounded = control("useRoundedProgressCover", "true");
    const vinyl = control("useRoundedProgressCover", "false");
    expect(vinyl.checked).toBe(true);
    expect(color.disabled).toBe(true);

    rounded.closest("label").click();
    expect(messages.at(-1).payload).toEqual({ key: "useRoundedProgressCover", value: true });
    expect(color.disabled).toBe(false);
    color.value = "#7834fe";
    color.dispatchEvent(new window.Event("change", { bubbles: true }));
    expect(messages.at(-1).payload).toEqual({ key: "coverProgressColor", value: "#7834fe" });

    settings.useRoundedProgressCover = true;
    settings.coverProgressColor = "#7834FE";
    loadSavedSettings();
    expect(rounded.checked).toBe(true);
    expect(color.value).toBe("#7834fe");
    vinyl.closest("label").click();
    expect(messages.at(-1).payload).toEqual({ key: "useRoundedProgressCover", value: false });
    expect(color.disabled).toBe(true);
  }));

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
