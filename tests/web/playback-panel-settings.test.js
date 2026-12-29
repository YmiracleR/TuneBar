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

  it("keeps the theme card selection and keyboard focus in sync with the saved theme", () => openSettings(({ window, messages, settings, loadSavedSettings }) => {
    const { document } = window;
    document.querySelector('[data-nav="general"]').click();
    const cards = [...document.querySelectorAll("[data-theme-value]")];
    const selectedThemes = () => cards.filter(card => card.getAttribute("aria-checked") === "true").map(card => card.dataset.themeValue);
    settings.toolWindowTheme = "Light";
    loadSavedSettings();
    expect(selectedThemes()).toEqual(["Light"]);

    const light = cards.find(card => card.dataset.themeValue === "Light");
    const dark = cards.find(card => card.dataset.themeValue === "Dark");
    light.focus();
    light.dispatchEvent(new window.KeyboardEvent("keydown", { key: "ArrowRight", bubbles: true }));
    expect(selectedThemes()).toEqual(["Dark"]);
    expect(document.activeElement).toBe(dark);
    expect(dark.tabIndex).toBe(0);
    expect(light.tabIndex).toBe(-1);
    expect(messages.at(-1).payload).toEqual({ key: "toolWindowTheme", value: "Dark" });
  }));
});

describe("playback panel settings in the current settings page", () => {
  it("edits and reloads three distinct quick playback sources", () => openSettings(({ window, messages, settings, loadSavedSettings }) => {
    const { document } = window;
    document.querySelector('[data-nav="sources"]').click();
    const slots = () => [...document.querySelectorAll("[data-quick-player-slot]")];
    const values = () => slots().map(trigger => trigger.value);
    const listbox = document.querySelector("#selectListbox");
    const choose = (slot, label) => {
      slots()[slot].click();
      const option = [...listbox.querySelectorAll('[role="option"]')].find(item => item.textContent.trim() === label);
      expect(option).toBeDefined();
      option.click();
    };
    expect(values()).toEqual(["QQMusic", "Netease", "Kugou"]);
    const cards = () => [...window.document.querySelectorAll("[data-player-card]")].map(card => card.dataset.playerCard);
    expect(cards()).toEqual(["qqmusic", "netease", "kugou", "applemusic", "sodamusic", "douyin", "browser"]);
    settings.customPlayerSources = [{ sourceAppUserModelId: "Spotify.exe", displayName: "Spotify", enabled: true }];
    loadSavedSettings();
    expect(cards()).toContain("custom-Spotify.exe");
    choose(2, "Spotify");
    choose(0, window.taskbarLyricsI18n.t("UI_NetEaseCloudMusic"));
    const expected = ["Netease", "QQMusic", "Spotify.exe"];
    expect(values()).toEqual(expected);
    expect(messages.at(-1).payload).toEqual({ key: "quickPlayerSources", value: expected });
    settings.quickPlayerSources = expected;
    loadSavedSettings();
    expect(values()).toEqual(expected);
    expect(document.activeElement).toBe(slots()[0]);
  }));

  it("operates the quick source listbox from the keyboard and returns focus to the trigger", () => openSettings(({ window, messages }) => {
    const { document } = window;
    document.querySelector('[data-nav="sources"]').click();
    const trigger = () => document.querySelector('[data-quick-player-slot="0"]');
    const listbox = document.querySelector("#selectListbox");
    const press = (element, key) => element.dispatchEvent(new window.KeyboardEvent("keydown", { key, bubbles: true }));
    trigger().focus();
    press(trigger(), "ArrowDown");
    expect(document.activeElement).toBe(listbox);
    expect(trigger().getAttribute("aria-expanded")).toBe("true");
    expect(listbox.querySelector('[aria-selected="true"]').textContent.trim()).toBe(window.taskbarLyricsI18n.t("UI_QQMusic"));
    const before = messages.length;
    press(listbox, "Escape");
    expect(messages).toHaveLength(before);
    expect(document.activeElement).toBe(trigger());
    press(trigger(), "ArrowDown");
    press(listbox, "ArrowDown");
    press(listbox, "Enter");
    expect(trigger().value).toBe("Netease");
    expect(document.activeElement).toBe(trigger());
    expect(trigger().getAttribute("aria-expanded")).toBe("false");
    expect(messages.at(-1).payload).toEqual({ key: "quickPlayerSources", value: ["Netease", "QQMusic", "Kugou"] });
  }));

  it("shows Douyin as a built-in source with its installed icon and recognition setting", () => openSettings(({ window, settings, messages, loadSavedSettings }) => {
    const { document } = window;
    const logo = "data:image/png;base64,iVBORw0KGgo=";
    settings.douyinIconDataUrl = logo;
    loadSavedSettings();

    const card = document.querySelector('[data-player-card="douyin"]');
    expect(card.classList.contains("enabled")).toBe(true);
    expect(card.querySelector("img").getAttribute("src")).toBe(logo);
    document.querySelector('[data-nav="sources"]').click();
    const trigger = document.querySelector("[data-quick-player-slot]");
    trigger.click();
    const listbox = document.querySelector("#selectListbox");
    expect([...listbox.querySelectorAll('[role="option"]')].some(option => option.textContent.includes(window.taskbarLyricsI18n.t("UI_Douyin")))).toBe(true);
    trigger.click();

    document.querySelector("#playerSettingsDialog").showModal = function () { this.setAttribute("open", ""); };
    card.querySelector("[data-player-settings]").click();
    expect(document.querySelector("#removePlayerSourceButton").hidden).toBe(true);
    const toggle = document.querySelector("#playerRecognitionToggle");
    toggle.checked = false;
    toggle.dispatchEvent(new window.Event("change", { bubbles: true }));
    expect(messages.at(-1).payload).toEqual({ key: "enableDouyin", value: false });
  }));

  it("updates recognition from a card, reranks enabled sources and marks disabled quick slots", () => openSettings(({ window, settings, messages, loadSavedSettings }) => {
    const { document } = window;
    settings.customPlayerSources = [{ sourceAppUserModelId: "Local.Player", displayName: "Local player", enabled: false }];
    loadSavedSettings();
    document.querySelector('[data-nav="sources"]').click();
    const toggle = id => document.querySelector(`[data-player-enabled="${id}"]`);
    const priority = id => document.querySelector(`[data-player-card="${id}"] .source-priority`)?.textContent;
    expect(priority("qqmusic")).toBe("#1");
    expect(priority("netease")).toBe("#2");

    toggle("qqmusic").focus();
    toggle("qqmusic").click();
    expect(messages.at(-1).payload).toEqual({ key: "enableQQMusic", value: false });
    expect(priority("qqmusic")).toBeUndefined();
    expect(priority("netease")).toBe("#1");
    expect(document.activeElement).toBe(toggle("qqmusic"));
    const slot = document.querySelector('[data-quick-player-slot="0"]').closest(".quick-player-slot");
    expect(slot.querySelector("[data-quick-player-slot]").value).toBe("QQMusic");
    expect(slot.querySelector(".quick-player-disabled")).not.toBeNull();

    toggle("custom-Local.Player").click();
    expect(messages.at(-1).payload).toEqual({ key: "customPlayerEnabled:Local.Player", value: true });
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
