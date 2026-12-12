#!/usr/bin/env node
/*
 * tools/icons.js — renders the PNG icons of MatBu from the SVG sources.
 *
 * Sources (hand-written SVG, the single source of truth; wwwroot/):
 *   favicon.svg                    minimal mark, 64 grid, legible at 16/32 px
 *   img/logo/matbu-mark.svg        detailed mark: rounded teal tile + white glyph (64 px and up)
 *   img/icon-maskable.svg          full-bleed PWA icon, glyph inside the 80 % safe zone
 *   (not rendered here: img/logo/matbu-logo.svg, matbu-logo-dark.svg, matbu-mono.svg)
 *
 * Output (wwwroot/img/):
 *   favicon-32.png          32x32   from favicon.svg (transparent corners)
 *   apple-touch-icon.png    180x180 from img/icon-maskable.svg (full bleed, opaque: iOS
 *                                    rounds the corners itself and shows transparency black)
 *   icon-192.png, icon-512.png       from img/logo/matbu-mark.svg (transparent corners)
 *   icon-maskable-192.png, icon-maskable-512.png   from img/icon-maskable.svg (opaque)
 *
 * How to run (from the repository root). Needs Node and playwright-core, which is NOT a
 * dependency of the repository: install it once into any directory outside the repo and
 * point NODE_PATH at its node_modules. On Windows Playwright's headless shell is used
 * (npx playwright-core install chromium-headless-shell; never Edge or Chrome there), elsewhere channel "msedge".
 *   once:        mkdir <dir> && cd <dir> && npm init -y && npm i playwright-core
 *   Git Bash:    NODE_PATH=<dir>/node_modules node tools/icons.js
 *   PowerShell:  $env:NODE_PATH="<dir>\node_modules"; node tools/icons.js
 *
 * Each SVG is shown as an <img> at exactly the target size and screenshotted, so the PNGs
 * are what a browser rasterises at that size. Re-run after every change to one of the SVG
 * sources and commit the PNGs together with the SVGs.
 */
'use strict';

const fs = require('fs');
const path = require('path');
const { chromium } = require('playwright-core');

const root = path.resolve(__dirname, '..');
const web = path.join(root, 'wwwroot');
const img = path.join(web, 'img');

const TILE = '#0b7f8a'; // brand teal, backdrop of the opaque (full-bleed) icons

const read = (file) => fs.readFileSync(path.join(web, file), 'utf8');
const dataUrl = (svg) => 'data:image/svg+xml;base64,' + Buffer.from(svg).toString('base64');

// One page per image: the SVG as <img> at exactly the target size, nothing else.
const svgPage = (file, size, background) => `<!doctype html><html><head><style>
  html,body{margin:0;padding:0;background:${background || 'transparent'};}
  img{display:block;width:${size}px;height:${size}px;}
</style></head><body><img src="${dataUrl(read(file))}" alt=""></body></html>`;

const jobs = [
  { out: 'favicon-32.png', size: 32, src: 'favicon.svg' },
  { out: 'icon-192.png', size: 192, src: 'img/logo/matbu-mark.svg' },
  { out: 'icon-512.png', size: 512, src: 'img/logo/matbu-mark.svg' },
  { out: 'icon-maskable-192.png', size: 192, src: 'img/icon-maskable.svg', background: TILE },
  { out: 'icon-maskable-512.png', size: 512, src: 'img/icon-maskable.svg', background: TILE },
  { out: 'apple-touch-icon.png', size: 180, src: 'img/icon-maskable.svg', background: TILE },
];

async function launch() {
  try {
    return await chromium.launch({ ...__launchTarget('msedge'), headless: true });
  } catch (err) {
    console.warn('Headless shell not usable (' + err.message.split('\n')[0] + '), trying Google Chrome.');
    return chromium.launch({ ...__launchTarget('chrome'), headless: true });
  }
}

(async () => {
  fs.mkdirSync(img, { recursive: true });
  const browser = await launch();
  try {
    for (const job of jobs) {
      const page = await browser.newPage({ viewport: { width: job.size, height: job.size }, deviceScaleFactor: 1 });
      await page.setContent(svgPage(job.src, job.size, job.background), { waitUntil: 'load' });
      const file = path.join(img, job.out);
      await page.screenshot({
        path: file,
        omitBackground: !job.background, // transparent only where the tile has rounded corners
        clip: { x: 0, y: 0, width: job.size, height: job.size },
      });
      await page.close();
      console.log('wrote ' + path.relative(root, file) + ' (' + job.size + 'x' + job.size + ', from ' + job.src + ')');
    }
  } finally {
    await browser.close();
  }
})().catch((err) => {
  console.error(err);
  process.exit(1);
});

// On Windows, Playwright's own headless shell instead of Edge/Chrome: at start-up Edge checks whether the
// Windows account has a blank password by signing in without one, and that counts as a failed logon.
// Playwright gives every launch a fresh profile, so every run costs one, and ten lock the account.
// Elsewhere (CI on Linux) the channel stays as it was; on Windows without a headless shell it stops.
function __launchTarget(channel) {
  if (process.platform !== 'win32') return channel ? { channel } : {};
  const fs = process.getBuiltinModule('fs'), path = process.getBuiltinModule('path');
  const custom = process.env.PLAYWRIGHT_BROWSERS_PATH;
  const root = custom && custom !== '0' ? custom : path.join(process.env.LOCALAPPDATA || '', 'ms-playwright');
  const shells = fs.existsSync(root) ? fs.readdirSync(root).filter(d => d.startsWith('chromium_headless_shell-')) : [];
  shells.sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]));
  for (const d of shells) {
    const exe = path.join(root, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe');
    if (fs.existsSync(exe)) return { executablePath: exe };
  }
  throw new Error(`No Playwright headless shell under ${root}: run "npx playwright-core install chromium-headless-shell" (never Edge or Chrome on Windows).`);
}
