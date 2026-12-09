(() => {
  const textAlignments = new Set(["Left", "Center", "Right"]);
  const panelMaterialDefaults = Object.freeze({
    embeddedPanelCornerRadius: 12,
    embeddedPanelTintOpacity: 0.65,
    embeddedPanelBlurAmount: 24,
    useBlackPanelBackground: false,
    floatingPanelBrightness: 0.25,
    floatingPanelTintOpacity: 0.55,
    floatingPanelBlurAmount: 32
  });

  function normalizeLyricsTextAlignment(value) {
    return textAlignments.has(value) ? value : "Left";
  }

  function normalizeControlPanelTriggers(state) {
    state.controlPanelTriggerMethod = state.controlPanelTriggerMethod === "Hover" ? "Hover" : "Click";
    state.controlPanelTriggerCover = state.controlPanelTriggerCover !== false;
    state.controlPanelTriggerLyrics = state.controlPanelTriggerLyrics === true;
    if (!state.controlPanelTriggerLyrics && (!state.controlPanelTriggerCover || state.showCover === false)) {
      if (state.showCover === false) state.controlPanelTriggerLyrics = true;
      else state.controlPanelTriggerCover = true;
    }
    return state;
  }

  window.taskbarLyricsSettingsState = {
    panelMaterialDefaults,
    normalizeControlPanelTriggers,
    create(nextState, previousState, foregroundColor) {
      return normalizeControlPanelTriggers({
        ...nextState,
        floatingWindowLayer: ["Desktop", "Window", "Fullscreen"].includes(nextState?.floatingWindowLayer)
          ? nextState.floatingWindowLayer : nextState?.forceAlwaysOnTop === false ? "Window" : "Fullscreen",
        floatingWindowWidth: nextState?.floatingWindowWidth ?? nextState?.windowWidth ?? 420,
        enableFloatingControlPanel: nextState?.enableFloatingControlPanel ?? nextState?.enableControlPanel ?? true,
        showFloatingBackground: nextState?.showFloatingBackground === true,
        floatingLyricsLayoutScalePercent: nextState?.floatingLyricsLayoutScalePercent ?? nextState?.lyricsLayoutScalePercent ?? 100,
        lyricsTextAlignment: normalizeLyricsTextAlignment(nextState?.lyricsTextAlignment),
        singleLineLyrics: nextState?.singleLineLyrics === true,
        showLyricSearchStatus: nextState?.showLyricSearchStatus !== false,
        taskbarAvoidanceEnabled: nextState?.taskbarAvoidanceEnabled !== false,
        coverPosition: nextState?.coverPosition === "Right" ? "Right" : "Left",
        embeddedPanelCornerRadius: boundedNumber(nextState?.embeddedPanelCornerRadius, 0, 32, panelMaterialDefaults.embeddedPanelCornerRadius),
        embeddedPanelTintOpacity: boundedNumber(nextState?.embeddedPanelTintOpacity, 0.1, 1, panelMaterialDefaults.embeddedPanelTintOpacity),
        embeddedPanelBlurAmount: boundedNumber(nextState?.embeddedPanelBlurAmount, 0, 64, panelMaterialDefaults.embeddedPanelBlurAmount),
        useBlackPanelBackground: nextState?.useBlackPanelBackground === true,
        useRoundedProgressCover: nextState?.useRoundedProgressCover === true,
        coverProgressColor: /^#[0-9a-f]{6}$/i.test(nextState?.coverProgressColor) ? nextState.coverProgressColor : "#20D6A0",
        floatingPanelBrightness: Number.isFinite(Number(nextState?.floatingPanelBrightness)) ? Math.min(1, Math.max(0, Number(nextState.floatingPanelBrightness))) : panelMaterialDefaults.floatingPanelBrightness,
        floatingPanelTintOpacity: Number.isFinite(Number(nextState?.floatingPanelTintOpacity)) ? Math.min(1, Math.max(0, Number(nextState.floatingPanelTintOpacity))) : panelMaterialDefaults.floatingPanelTintOpacity,
        floatingPanelBlurAmount: Number.isFinite(Number(nextState?.floatingPanelBlurAmount)) ? Math.min(64, Math.max(0, Number(nextState.floatingPanelBlurAmount))) : panelMaterialDefaults.floatingPanelBlurAmount,
        page: previousState?.page ?? "sources",
        foregroundColor,
        trackOffsetSourceFilter: previousState?.trackOffsetSourceFilter ?? "All",
        trackOffsetSort: previousState?.trackOffsetSort ?? "updated"
      });
    }
  };

  function boundedNumber(value, low, high, fallback) {
    return value != null && Number.isFinite(Number(value)) ? Math.min(high, Math.max(low, Number(value))) : fallback;
  }
})();
