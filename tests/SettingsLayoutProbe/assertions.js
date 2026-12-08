// Runs against the production HTML, CSS and JS in a real WebView2 renderer.
(async () => {
  const failures = [];
  const wait = () => new Promise(resolve => setTimeout(resolve, 260));
  const $ = selector => document.querySelector(selector);
  const pageStack = $('#appShell > .workspace > .page-stack');
  const selectPage = async button => {
    button.click();
    const page = pageStack.querySelector(`:scope > [data-page="${button.dataset.nav}"]`);
    if (!page) throw new Error(`page is outside the workspace: ${button.dataset.nav}`);
    await Promise.allSettled(page.getAnimations().map(animation => animation.finished));
    await wait();
    if (!page.classList.contains('active') || page.hasAttribute('inert') ||
        button.getAttribute('aria-current') !== 'page' ||
        [...pageStack.children].some(other => other !== page && getComputedStyle(other).display !== 'none'))
      throw new Error(`page did not activate on its own: ${button.dataset.nav}`);
    return page;
  };
  const visible = (element, label, container = null) => {
    const rect = element.getBoundingClientRect();
    const clip = container?.getBoundingClientRect() || { left: 0, top: 0, right: innerWidth, bottom: innerHeight };
    if (rect.width <= 0 || rect.height <= 0 || rect.left < clip.left - 1 || rect.top < clip.top - 1 ||
        rect.right > clip.right + 1 || rect.bottom > clip.bottom + 1)
      failures.push(`${label}: bounds=${JSON.stringify(rect.toJSON())}, clip=${JSON.stringify(clip)}`);
    return rect;
  };
  try {
    await document.fonts.ready;
    await wait();
    visible($('#restoreButton'), 'restore button clipped');
    visible($('#sidebarToggle'), 'sidebar toggle clipped');
    const about = $('[data-nav="about"]');
    about.focus();
    await wait();
    visible(about, 'last keyboard-focused navigation item clipped', $('.nav'));
    $('#sidebarToggle').click();
    await wait();
    visible($('.page.active'), 'page clipped with collapsed sidebar', pageStack);
    visible($('#sidebarToggle'), 'collapsed sidebar toggle clipped');
    $('#sidebarToggle').click();
    await wait();
    const pageControls = {
      sources: '#quickPlayerSources',
      lyrics: '[data-setting="autoHideWhenNoPlayback"]',
      displayArea: '#displayMonitorList',
      general: '#clearCacheButton',
      about: '#aboutHeading'
    };
    for (const button of document.querySelectorAll('[data-nav]')) {
      const page = await selectPage(button);
      const pageContent = page.querySelector(':scope > .page-inner');
      if (!pageContent?.querySelector(pageControls[button.dataset.nav]))
        failures.push(`controls outside their page: ${button.dataset.nav}`);
      page.scrollTop = page.scrollHeight;
      await wait();
      visible(page, `page ${button.dataset.nav} outside viewport`);
      visible(page, `page ${button.dataset.nav} outside workspace`, pageStack);
      visible($('#sidebarToggle'), `sidebar clipped on ${button.dataset.nav}`);
      if (page.scrollWidth > page.clientWidth + 1) {
        const rightEdge = page.getBoundingClientRect().left + page.clientWidth - parseFloat(getComputedStyle(page).paddingRight);
        const overflow = [...page.querySelectorAll('*')].filter(element => {
          const rect = element.getBoundingClientRect();
          return rect.width && rect.right > rightEdge + 1;
        }).slice(0, 6).map(element => element.id || element.className || element.tagName);
        failures.push(`horizontal overflow: ${button.dataset.nav} (${page.scrollWidth}/${page.clientWidth}, ${overflow.join(', ')})`);
      }
      const last = pageContent?.lastElementChild;
      if (last && last.getBoundingClientRect().bottom > page.getBoundingClientRect().bottom + 1)
        failures.push(`page end unreachable: ${button.dataset.nav}`);
    }
    $('#restoreButton').click();
    await wait();
    visible($('#confirmRestore'), 'restore confirmation clipped');
    $('#restoreDialog').close();
    await selectPage($('[data-nav="sources"]'));
    $('[data-player-settings]').click();
    await wait();
    const body = $('#playerDrawerBody');
    body.scrollTop = body.scrollHeight;
    visible(body, 'player drawer body outside viewport');
    const last = [...body.children].findLast(element => element.getBoundingClientRect().height > 0);
    if (last && last.getBoundingClientRect().bottom > body.getBoundingClientRect().bottom + 1)
      failures.push('player drawer end unreachable');
    $('#playerSettingsDialog').close();
  } catch (error) { failures.push(String(error.stack || error)); }
  window.chrome.webview.postMessage({ layoutProbe: { viewport: [innerWidth, innerHeight], dpr: devicePixelRatio, failures } });
})();
