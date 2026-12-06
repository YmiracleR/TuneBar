(() => {
  const page = document.querySelector('[data-page="displayArea"]');

  function sync(state) {
    if (!page || !state) return;
    page.querySelectorAll('[data-presentation-mode]').forEach(element => {
      element.hidden = element.dataset.presentationMode !== 'embedded';
    });
  }

  window.taskbarLyricsDisplayPresentation = { sync };
})();
