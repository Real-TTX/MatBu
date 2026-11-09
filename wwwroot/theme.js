(function () {
  const modes = ['system', 'light', 'dark'];
  const labels = { system: 'System', light: 'Hell', dark: 'Dunkel' };
  // The status bar (theme-color) takes the colour of the top bar, so on iOS and Android it reads as one surface.
  const barColors = { light: '#ffffff', dark: '#173034' };
  const media = window.matchMedia('(prefers-color-scheme: dark)');
  const buttons = () => document.querySelectorAll('[data-theme-toggle]');
  function apply(mode) {
    const actual = mode === 'system' ? (media.matches ? 'dark' : 'light') : mode;
    document.documentElement.dataset.theme = actual;
    for (const meta of document.querySelectorAll('meta[data-theme-color]')) meta.content = barColors[actual];
    for (const control of buttons()) {
      control.textContent = actual === 'dark' ? '☾' : actual === 'light' ? '☀' : '◐';
      control.setAttribute('aria-label', `Darstellung: ${labels[mode]}`);
      control.title = `Darstellung: ${labels[mode]} (klicken zum Wechseln)`;
      control.dataset.mode = mode;
    }
  }
  function read() { try { return localStorage.getItem('matbu-theme'); } catch { return null; } }
  function setMode(mode) { try { localStorage.setItem('matbu-theme', mode); } catch { /* private mode */ } apply(mode); }
  const initial = read();
  apply(modes.includes(initial) ? initial : 'system');
  document.addEventListener('click', event => {
    const control = event.target.closest('[data-theme-toggle]');
    if (!control) return;
    const current = control.dataset.mode || 'system';
    setMode(modes[(modes.indexOf(current) + 1) % modes.length]);
  });
  media.addEventListener?.('change', () => {
    if ((read() || 'system') === 'system') apply('system');
  });
})();
