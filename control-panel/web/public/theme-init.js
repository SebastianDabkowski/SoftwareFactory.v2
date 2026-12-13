// Runs before the portal stylesheet so the first frame uses the saved palette.
(() => {
  let saved;
  try { saved = localStorage.getItem('softwarefactory.theme'); } catch { /* Storage is optional. */ }
  const theme = saved === 'light' || saved === 'dark'
    ? saved : matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
  document.documentElement.dataset.theme = theme;
  document.documentElement.style.colorScheme = theme;
})();
