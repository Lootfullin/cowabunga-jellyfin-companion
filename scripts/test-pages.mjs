import fs from 'node:fs';
import vm from 'node:vm';
import assert from 'node:assert/strict';
const directory = new URL('../src/Jellyfin.Plugin.Companion/Web/', import.meta.url);
for (const name of ['Companion', 'Resolver', 'Metadata', 'Artwork']) {
  const html = fs.readFileSync(new URL(name + '.html', directory), 'utf8');
  assert(!html.includes('\uFFFD'), `${name}: corrupt UTF-8`);
  assert(!html.includes('192.168.1.127'), `${name}: must not contain hardcoded personal LAN IP`);
  assert(html.includes('0a281de0-d3c8-43ef-bf2d-5fac17fbb8c6'), `${name}: plugin ID`);
  assert(!/(c61d7897-a923|a8f3c2e1-4b5d|6f2d1a54-9c6e)/.test(html), `${name}: legacy plugin ID`);
  for (const [, script] of html.matchAll(/<script[^>]*>([\s\S]*?)<\/script>/gi)) new vm.Script(script, { filename: name + '.html' });
  console.log(`PASS: ${name} JavaScript syntax, UTF-8 and plugin identity`);
}
const normalizeId = value => value.replace(/-/g, '').toLowerCase();
assert.equal(normalizeId('ABCDEF12-1234-5678-9ABC-DEF012345678'), normalizeId('abcdef12123456789abcdef012345678'));
const resolver = fs.readFileSync(new URL('Resolver.html', directory), 'utf8');
assert(!resolver.includes('config.Enabled'), 'Resolver page must not toggle the entire plugin');
const companion = fs.readFileSync(new URL('Companion.html', directory), 'utf8');
assert(companion.includes('if (!configLoaded)'), 'Companion page must block saving before config finishes loading');
assert(!companion.includes('Promise.all([ApiClient.getPluginConfiguration'), 'Companion page must load config independently from Status');
for (const qbitKey of [
  'TvQbitUrl', 'TvQbitApiKey', 'TvQbitUsername', 'TvQbitPassword',
  'TvQbitDownloadPath', 'TvQbitClientPath', 'TvQbitSaveMode',
  'TvQbitMoviePath', 'TvQbitAnimationPath', 'TvQbitSeriesPath',
  'TvQbitMovieTemplate', 'TvQbitSeriesTemplate',
  'TvQbitMovieCategory', 'TvQbitAnimationCategory', 'TvQbitSeriesCategory',
  'TvQbitAskFolder',
]) {
  assert(companion.includes(qbitKey), `Companion page must preserve ${qbitKey}`);
}
assert(!companion.includes('<textarea id="TvPathMappings"'), 'Companion page must not expose raw => textarea for TvPathMappings');
for (const marker of [
  'TvPlaybackModeAuto',
  'TvPlaybackModeDirect',
  'id="TvPathBuilderWrap"',
  'TvPathRows',
  'TvPathAddRow',
  'TvPathAutoDetect',
  "request('SmbShares')",
  'collectPathMappings',
]) {
  assert(companion.includes(marker), `Companion page must include visual path builder marker ${marker}`);
}
assert(!companion.includes('placeholder="P:\\'), 'Companion page must use neutral non-Windows-only placeholders');
assert(!companion.includes("placeholder = 'P:\\\\"), 'Companion path builder must use neutral placeholder');
assert(!resolver.includes('placeholder="P:\\'), 'Resolver page must use neutral placeholder');
const sampleFnMatch = companion.match(/function renderTemplateSample\(basePath, tpl, sample, leaf\) \{[\s\S]*?\n    \}/);
assert(sampleFnMatch, 'Companion page must define renderTemplateSample');
const renderTemplateSample = vm.runInNewContext(`(${sampleFnMatch[0]})`);
const seriesSample = { year: '2026', original: 'VisionQuest', title: 'Квест Вижна', tmdb: '245927', isSeries: true };
assert.equal(
  renderTemplateSample('/media/shows', '({year}) {original_title}', seriesSample, 'VisionQuest (2026)/Season 1/S01E01.mkv'),
  'Пример: /media/shows/(2026) VisionQuest/VisionQuest (2026)/Season 1/S01E01.mkv'
);
assert.equal(
  renderTemplateSample('D:\\Shows', '({year}) {original_title}', seriesSample, 'VisionQuest (2026)/Season 1/S01E01.mkv'),
  'Пример: D:\\Shows\\(2026) VisionQuest\\VisionQuest (2026)\\Season 1\\S01E01.mkv'
);
console.log('PASS: Companion qBittorrent config load/save guards, neutral paths, and visual path builder');
