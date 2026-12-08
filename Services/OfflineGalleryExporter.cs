using System.Drawing.Imaging;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BdaSignalRadar.Models;

namespace BdaSignalRadar.Services;

/// <summary>
/// Exports a collection of CapturedArtItem frames into a 100% self-contained, single-file
/// offline HTML gallery (inline CSS + JS + embedded Base64 PNGs, zero CDN/external links).
/// </summary>
public static class OfflineGalleryExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.Default // Escapes <, >, & safely for inline <script> embedding
    };

    public static string BuildStandardPngFilename(DateTime timestamp, string seedHex)
    {
        string clean = string.IsNullOrWhiteSpace(seedHex) ? "00000000" : seedHex.Trim().ToLowerInvariant();
        string seed8 = clean.Length >= 8 ? clean[..8] : clean.PadRight(8, '0');
        return $"fractal_jitter_{timestamp:yyyyMMdd_HHmmss}_{seed8}.png";
    }

    public static string EncodeBitmapToPngBase64(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        return Convert.ToBase64String(ms.ToArray());
    }

    public static void ExportHtml(string filePath, IReadOnlyList<CapturedArtItem> items)
    {
        string jsonPayload = JsonSerializer.Serialize(items, JsonOptions);
        // Extra safety against closing script tags inside embedded JSON
        jsonPayload = jsonPayload.Replace("</", "<\\/", StringComparison.Ordinal);

        string generatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        string html = BuildHtmlTemplate(jsonPayload, generatedAt, items.Count);
        File.WriteAllText(filePath, html, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string BuildHtmlTemplate(string embeddedJson, string generatedAt, int initialCount)
    {
        return $$"""
<!DOCTYPE html>
<html lang="pt-BR">
<head>
  <meta charset="UTF-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>BDA Signal Radar — Galeria Offline Jitter RNG ({{initialCount}} frames)</title>
  <style>
    :root {
      --bg-root: #0b0e14;
      --bg-surface: #121721;
      --bg-elevated: #1a2130;
      --bg-console: #090c11;
      --border-subtle: #263042;
      --border-strong: #374661;
      --text-primary: #e6edf3;
      --text-secondary: #9aa7b8;
      --text-muted: #6c798c;
      --accent-cyan: #2dd4bf;
      --accent-emerald: #34d399;
      --accent-blue: #38bdf8;
      --accent-amber: #fbbf24;
      --accent-rose: #fb7185;
      --font-ui: "Segoe UI", -apple-system, BlinkMacSystemFont, Roboto, sans-serif;
      --font-mono: "Consolas", "Cascadia Code", "Courier New", monospace;
    }

    * { box-sizing: border-box; margin: 0; padding: 0; }

    body {
      background: var(--bg-root);
      color: var(--text-primary);
      font-family: var(--font-ui);
      min-height: 100vh;
      display: flex;
      flex-direction: column;
    }

    header.topbar {
      position: sticky;
      top: 0;
      z-index: 20;
      background: rgba(18, 23, 33, 0.95);
      backdrop-filter: blur(8px);
      border-bottom: 1px solid var(--border-subtle);
      padding: 12px 20px;
      display: flex;
      flex-wrap: wrap;
      gap: 12px;
      align-items: center;
      justify-content: space-between;
    }

    .brand {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .brand h1 {
      font-size: 1.08rem;
      font-weight: 700;
      letter-spacing: 0.02em;
      color: var(--accent-cyan);
    }

    .brand .subtitle {
      font-size: 0.78rem;
      color: var(--text-secondary);
      font-family: var(--font-mono);
    }

    .toolbar {
      display: flex;
      flex-wrap: wrap;
      gap: 8px;
      align-items: center;
    }

    .toolbar select,
    .toolbar input[type="search"] {
      background: var(--bg-console);
      color: var(--text-primary);
      border: 1px solid var(--border-strong);
      border-radius: 6px;
      padding: 7px 10px;
      font-size: 0.84rem;
      font-family: var(--font-ui);
      outline: none;
    }

    .toolbar input[type="search"] {
      min-width: 220px;
      font-family: var(--font-mono);
    }

    .toolbar select:focus,
    .toolbar input[type="search"]:focus {
      border-color: var(--accent-cyan);
    }

    .btn {
      background: var(--bg-elevated);
      color: var(--text-primary);
      border: 1px solid var(--border-strong);
      border-radius: 6px;
      padding: 7px 12px;
      font-size: 0.82rem;
      font-weight: 600;
      cursor: pointer;
      transition: background 0.15s ease, border-color 0.15s ease, transform 0.08s ease;
      display: inline-flex;
      align-items: center;
      gap: 6px;
      white-space: nowrap;
    }

    .btn:hover {
      background: #232d40;
      border-color: var(--accent-cyan);
    }

    .btn:active { transform: translateY(1px); }

    .btn-primary {
      background: #0f766e;
      border-color: var(--accent-cyan);
      color: #f0fdfa;
    }

    .btn-primary:hover { background: #115e59; }

    .btn-emerald {
      background: #065f46;
      border-color: var(--accent-emerald);
      color: #ecfdf5;
    }

    .btn-emerald:hover { background: #047857; }

    main {
      flex: 1;
      padding: 20px;
      max-width: 1680px;
      width: 100%;
      margin: 0 auto;
    }

    .stats-bar {
      display: flex;
      flex-wrap: wrap;
      justify-content: space-between;
      align-items: center;
      gap: 10px;
      margin-bottom: 16px;
      padding: 8px 12px;
      background: var(--bg-surface);
      border: 1px solid var(--border-subtle);
      border-radius: 8px;
      font-size: 0.82rem;
      font-family: var(--font-mono);
      color: var(--text-secondary);
    }

    .stats-bar strong { color: var(--accent-emerald); }

    .grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(300px, 1fr));
      gap: 16px;
    }

    .card {
      background: var(--bg-surface);
      border: 1px solid var(--border-subtle);
      border-radius: 10px;
      overflow: hidden;
      display: flex;
      flex-direction: column;
      cursor: pointer;
      transition: transform 0.16s ease, border-color 0.16s ease, box-shadow 0.16s ease;
    }

    .card:hover {
      transform: translateY(-2px);
      border-color: var(--accent-cyan);
      box-shadow: 0 10px 26px rgba(0, 0, 0, 0.45);
    }

    .thumb-wrap {
      position: relative;
      aspect-ratio: 16 / 10;
      background: var(--bg-console);
      overflow: hidden;
      border-bottom: 1px solid var(--border-subtle);
    }

    .thumb-wrap img {
      width: 100%;
      height: 100%;
      object-fit: cover;
      display: block;
      transition: transform 0.25s ease;
    }

    .card:hover .thumb-wrap img { transform: scale(1.03); }

    .badge-alg {
      position: absolute;
      top: 8px;
      left: 8px;
      background: rgba(9, 12, 17, 0.86);
      border: 1px solid rgba(45, 212, 191, 0.45);
      color: var(--accent-cyan);
      padding: 3px 8px;
      border-radius: 999px;
      font-size: 0.72rem;
      font-weight: 600;
      max-width: calc(100% - 16px);
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .card-body {
      padding: 11px 12px 12px;
      display: flex;
      flex-direction: column;
      gap: 8px;
    }

    .card-meta {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 8px;
      font-family: var(--font-mono);
      font-size: 0.78rem;
    }

    .seed-pref {
      color: var(--accent-emerald);
      font-weight: 700;
    }

    .jitter-pill {
      color: var(--accent-amber);
      background: rgba(251, 191, 36, 0.1);
      border: 1px solid rgba(251, 191, 36, 0.3);
      border-radius: 4px;
      padding: 2px 6px;
      font-size: 0.72rem;
      white-space: nowrap;
    }

    .card-sub {
      display: flex;
      justify-content: space-between;
      font-size: 0.73rem;
      color: var(--text-muted);
      font-family: var(--font-mono);
    }

    .swatches {
      display: grid;
      grid-template-columns: repeat(5, 1fr);
      gap: 4px;
      margin-top: 2px;
    }

    .swatch {
      border-radius: 4px;
      padding: 5px 2px;
      text-align: center;
      font-family: var(--font-mono);
      font-size: 0.63rem;
      font-weight: 700;
      border: 1px solid rgba(255, 255, 255, 0.14);
      user-select: all;
      transition: transform 0.12s ease;
    }

    .swatch:hover { transform: scale(1.05); }

    .empty-state {
      text-align: center;
      padding: 64px 20px;
      color: var(--text-muted);
      border: 1px dashed var(--border-strong);
      border-radius: 10px;
      background: var(--bg-surface);
    }

    /* Lightbox Modal */
    .modal-backdrop {
      position: fixed;
      inset: 0;
      z-index: 100;
      background: rgba(5, 8, 13, 0.88);
      backdrop-filter: blur(6px);
      display: none;
      align-items: center;
      justify-content: center;
      padding: 18px;
    }

    .modal-backdrop.open { display: flex; }

    .modal-dialog {
      background: var(--bg-surface);
      border: 1px solid var(--border-strong);
      border-radius: 12px;
      width: min(1240px, 100%);
      max-height: 92vh;
      display: grid;
      grid-template-columns: minmax(0, 1.55fr) minmax(300px, 0.95fr);
      overflow: hidden;
      box-shadow: 0 24px 64px rgba(0, 0, 0, 0.75);
    }

    @media (max-width: 900px) {
      .modal-dialog {
        grid-template-columns: 1fr;
        max-height: 95vh;
        overflow-y: auto;
      }
    }

    .modal-media {
      background: var(--bg-console);
      display: flex;
      align-items: center;
      justify-content: center;
      position: relative;
      min-height: 300px;
      padding: 12px;
    }

    .modal-media img {
      max-width: 100%;
      max-height: 82vh;
      object-fit: contain;
      border-radius: 6px;
      border: 1px solid var(--border-subtle);
    }

    .nav-arrow {
      position: absolute;
      top: 50%;
      transform: translateY(-50%);
      background: rgba(15, 20, 30, 0.8);
      color: var(--text-primary);
      border: 1px solid var(--border-strong);
      width: 38px;
      height: 48px;
      border-radius: 8px;
      font-size: 1.25rem;
      cursor: pointer;
    }

    .nav-arrow:hover { border-color: var(--accent-cyan); color: var(--accent-cyan); }
    .nav-prev { left: 12px; }
    .nav-next { right: 12px; }

    .modal-info {
      padding: 16px 18px;
      border-left: 1px solid var(--border-subtle);
      display: flex;
      flex-direction: column;
      gap: 12px;
      overflow-y: auto;
      max-height: 92vh;
    }

    .modal-header {
      display: flex;
      justify-content: space-between;
      align-items: flex-start;
      gap: 10px;
      border-bottom: 1px solid var(--border-subtle);
      padding-bottom: 10px;
    }

    .modal-header h2 {
      font-size: 1.0rem;
      color: var(--accent-cyan);
    }

    .modal-close {
      background: transparent;
      border: 1px solid var(--border-strong);
      color: var(--text-secondary);
      border-radius: 6px;
      width: 30px;
      height: 30px;
      font-size: 1.1rem;
      cursor: pointer;
      flex-shrink: 0;
    }

    .modal-close:hover { color: var(--accent-rose); border-color: var(--accent-rose); }

    .field-block {
      display: flex;
      flex-direction: column;
      gap: 5px;
    }

    .field-label {
      font-size: 0.72rem;
      text-transform: uppercase;
      letter-spacing: 0.05em;
      color: var(--text-muted);
      font-weight: 700;
    }

    .seed-box {
      background: var(--bg-console);
      border: 1px solid var(--border-subtle);
      border-radius: 6px;
      padding: 8px;
      font-family: var(--font-mono);
      font-size: 0.78rem;
      color: var(--accent-emerald);
      word-break: break-all;
      line-height: 1.4;
    }

    .kv-grid {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: 8px;
    }

    .kv-item {
      background: var(--bg-elevated);
      border: 1px solid var(--border-subtle);
      border-radius: 6px;
      padding: 7px 9px;
    }

    .kv-item .k {
      font-size: 0.68rem;
      color: var(--text-muted);
      text-transform: uppercase;
    }

    .kv-item .v {
      font-family: var(--font-mono);
      font-size: 0.80rem;
      color: var(--text-primary);
      margin-top: 2px;
      word-break: break-word;
    }

    .modal-actions {
      display: flex;
      flex-wrap: wrap;
      gap: 8px;
      margin-top: auto;
      padding-top: 8px;
      border-top: 1px solid var(--border-subtle);
    }

    .modal-actions .btn { flex: 1; justify-content: center; }

    .toast {
      position: fixed;
      bottom: 20px;
      right: 20px;
      z-index: 200;
      background: var(--bg-elevated);
      color: var(--accent-emerald);
      border: 1px solid var(--accent-emerald);
      border-radius: 8px;
      padding: 10px 14px;
      font-family: var(--font-mono);
      font-size: 0.82rem;
      box-shadow: 0 10px 30px rgba(0, 0, 0, 0.5);
      opacity: 0;
      transform: translateY(10px);
      pointer-events: none;
      transition: opacity 0.2s ease, transform 0.2s ease;
    }

    .toast.show { opacity: 1; transform: translateY(0); }
  </style>
</head>
<body>
  <header class="topbar">
    <div class="brand">
      <h1>BDA Signal Radar — Galeria Offline (Jitter RNG)</h1>
      <span class="subtitle">Arquivo único 100% offline • Exportado em {{generatedAt}}</span>
    </div>
    <div class="toolbar">
      <select id="filterAlgorithm" title="Filtrar por Algoritmo">
        <option value="">Todos os Algoritmos</option>
      </select>
      <input id="searchSeed" type="search" placeholder="Buscar por trecho da Seed / UInt64..." />
      <button id="btnExportJson" class="btn" type="button">Exportar Metadados (.json)</button>
      <button id="btnImportJson" class="btn btn-primary" type="button">Importar Galeria (.json)</button>
      <input id="fileImportInput" type="file" accept=".json,application/json" multiple hidden />
    </div>
  </header>

  <main>
    <div class="stats-bar">
      <span id="statsCounter">Exibindo <strong>0</strong> de <strong>0</strong> frames</span>
      <span>Clique em qualquer cartão para abrir o Lightbox • Clique em um swatch #HEX para copiar</span>
    </div>
    <section id="galleryGrid" class="grid"></section>
    <div id="emptyState" class="empty-state" style="display:none;">
      Nenhum frame encontrado para os filtros aplicados.
    </div>
  </main>

  <!-- Lightbox Modal -->
  <div id="lightboxModal" class="modal-backdrop" role="dialog" aria-modal="true">
    <div class="modal-dialog">
      <div class="modal-media">
        <button id="btnPrev" class="nav-arrow nav-prev" type="button" title="Anterior (←)">‹</button>
        <img id="modalImg" alt="Arte Fractal Jitter RNG" />
        <button id="btnNext" class="nav-arrow nav-next" type="button" title="Próximo (→)">›</button>
      </div>
      <aside class="modal-info">
        <div class="modal-header">
          <div>
            <h2 id="modalAlgorithm">—</h2>
            <div id="modalTimestamp" style="font-size:0.75rem;color:var(--text-muted);font-family:var(--font-mono);margin-top:2px;">—</div>
          </div>
          <button id="btnCloseModal" class="modal-close" type="button" title="Fechar (Esc)">×</button>
        </div>

        <div class="field-block">
          <div style="display:flex;justify-content:space-between;align-items:center;">
            <span class="field-label">Seed Hex (256-bit SHA-256)</span>
            <button id="btnCopySeed" class="btn" type="button" style="padding:3px 9px;font-size:0.74rem;">Copiar</button>
          </div>
          <div id="modalSeedHex" class="seed-box">—</div>
        </div>

        <div class="kv-grid">
          <div class="kv-item"><div class="k">Seed UInt64</div><div id="modalSeedU64" class="v">—</div></div>
          <div class="kv-item"><div class="k">Jitter USB</div><div id="modalJitter" class="v">—</div></div>
          <div class="kv-item"><div class="k">Entropia Bruta</div><div id="modalEntropy" class="v">—</div></div>
          <div class="kv-item"><div class="k">Constante C</div><div id="modalConstC" class="v">—</div></div>
          <div class="kv-item"><div class="k">Iterações</div><div id="modalIter" class="v">—</div></div>
          <div class="kv-item"><div class="k">Escala / Zoom</div><div id="modalZoom" class="v">—</div></div>
          <div class="kv-item"><div class="k">Caos / Distorção</div><div id="modalChaosDist" class="v">—</div></div>
          <div class="kv-item"><div class="k">Paleta / Fase</div><div id="modalPaletteInfo" class="v">—</div></div>
          <div class="kv-item"><div class="k">Resolução</div><div id="modalResolution" class="v">—</div></div>
          <div class="kv-item"><div class="k">Centro (X, Y)</div><div id="modalCenter" class="v">—</div></div>
        </div>

        <div class="field-block">
          <span class="field-label">Paleta (5 blocos #HEX)</span>
          <div id="modalSwatches" class="swatches"></div>
        </div>

        <div class="modal-actions">
          <button id="btnDownloadPng" class="btn btn-emerald" type="button">Baixar PNG</button>
        </div>
      </aside>
    </div>
  </div>

  <div id="toast" class="toast"></div>

  <script id="gallery-data" type="application/json">{{embeddedJson}}</script>
  <script>
    (function () {
      let allItems = [];
      let filteredItems = [];
      let currentIndex = -1;

      const gridEl = document.getElementById('galleryGrid');
      const emptyEl = document.getElementById('emptyState');
      const statsEl = document.getElementById('statsCounter');
      const filterAlgEl = document.getElementById('filterAlgorithm');
      const searchSeedEl = document.getElementById('searchSeed');
      const btnExportJson = document.getElementById('btnExportJson');
      const btnImportJson = document.getElementById('btnImportJson');
      const fileImportInput = document.getElementById('fileImportInput');

      const modalEl = document.getElementById('lightboxModal');
      const modalImg = document.getElementById('modalImg');
      const modalAlgorithm = document.getElementById('modalAlgorithm');
      const modalTimestamp = document.getElementById('modalTimestamp');
      const modalSeedHex = document.getElementById('modalSeedHex');
      const modalSeedU64 = document.getElementById('modalSeedU64');
      const modalJitter = document.getElementById('modalJitter');
      const modalEntropy = document.getElementById('modalEntropy');
      const modalConstC = document.getElementById('modalConstC');
      const modalIter = document.getElementById('modalIter');
      const modalZoom = document.getElementById('modalZoom');
      const modalChaosDist = document.getElementById('modalChaosDist');
      const modalPaletteInfo = document.getElementById('modalPaletteInfo');
      const modalResolution = document.getElementById('modalResolution');
      const modalCenter = document.getElementById('modalCenter');
      const modalSwatches = document.getElementById('modalSwatches');
      const btnCopySeed = document.getElementById('btnCopySeed');
      const btnDownloadPng = document.getElementById('btnDownloadPng');
      const btnCloseModal = document.getElementById('btnCloseModal');
      const btnPrev = document.getElementById('btnPrev');
      const btnNext = document.getElementById('btnNext');
      const toastEl = document.getElementById('toast');

      let toastTimer = null;
      function showToast(msg) {
        toastEl.textContent = msg;
        toastEl.classList.add('show');
        clearTimeout(toastTimer);
        toastTimer = setTimeout(() => toastEl.classList.remove('show'), 2400);
      }

      function copyText(text, label) {
        if (!text) return;
        if (navigator.clipboard && navigator.clipboard.writeText) {
          navigator.clipboard.writeText(text).then(() => showToast(label + ' copiado!')).catch(() => fallbackCopy(text, label));
        } else {
          fallbackCopy(text, label);
        }
      }

      function fallbackCopy(text, label) {
        const ta = document.createElement('textarea');
        ta.value = text;
        ta.style.position = 'fixed';
        ta.style.opacity = '0';
        document.body.appendChild(ta);
        ta.focus();
        ta.select();
        try { document.execCommand('copy'); showToast(label + ' copiado!'); } catch (_) {}
        document.body.removeChild(ta);
      }

      function textColorForHex(hex) {
        if (!hex || hex.length < 7) return '#ffffff';
        const r = parseInt(hex.slice(1, 3), 16) || 0;
        const g = parseInt(hex.slice(3, 5), 16) || 0;
        const b = parseInt(hex.slice(5, 7), 16) || 0;
        return (0.299 * r + 0.587 * g + 0.114 * b) > 138 ? '#0b0e14' : '#f8fafc';
      }

      function formatDate(iso) {
        if (!iso) return '—';
        const d = new Date(iso);
        if (isNaN(d.getTime())) return String(iso);
        return d.toLocaleString('pt-BR');
      }

      function formatPngFilename(item) {
        const d = new Date(item.timestamp || Date.now());
        const pad = n => String(n).padStart(2, '0');
        const stamp = isNaN(d.getTime())
          ? '00000000_000000'
          : `${d.getFullYear()}${pad(d.getMonth() + 1)}${pad(d.getDate())}_${pad(d.getHours())}${pad(d.getMinutes())}${pad(d.getSeconds())}`;
        const seed8 = String(item.seedHex || '00000000').toLowerCase().slice(0, 8).padEnd(8, '0');
        return `fractal_jitter_${stamp}_${seed8}.png`;
      }

      function buildDataUrl(base64) {
        if (!base64) return '';
        return base64.startsWith('data:') ? base64 : 'data:image/png;base64,' + base64;
      }

      function rebuildAlgorithmFilter() {
        const current = filterAlgEl.value;
        const algs = Array.from(new Set(allItems.map(i => i.algorithm).filter(Boolean))).sort();
        filterAlgEl.innerHTML = '<option value="">Todos os Algoritmos</option>';
        for (const alg of algs) {
          const opt = document.createElement('option');
          opt.value = alg;
          opt.textContent = alg;
          filterAlgEl.appendChild(opt);
        }
        if (algs.includes(current)) filterAlgEl.value = current;
      }

      function applyFilters() {
        const alg = filterAlgEl.value;
        const q = searchSeedEl.value.trim().toLowerCase();

        filteredItems = allItems.filter(item => {
          if (alg && item.algorithm !== alg) return false;
          if (q) {
            const hay = `${item.seedHex || ''} ${item.seedUInt64 || ''} ${item.algorithm || ''} ${(item.paletteHex || []).join(' ')}`.toLowerCase();
            if (!hay.includes(q)) return false;
          }
          return true;
        });

        renderGrid();
      }

      function createSwatchElement(hex) {
        const el = document.createElement('div');
        el.className = 'swatch';
        el.style.backgroundColor = hex;
        el.style.color = textColorForHex(hex);
        el.textContent = hex;
        el.title = 'Clique para copiar ' + hex;
        el.addEventListener('click', ev => {
          ev.stopPropagation();
          copyText(hex, 'Cor ' + hex);
        });
        return el;
      }

      function renderGrid() {
        statsEl.innerHTML = `Exibindo <strong>${filteredItems.length}</strong> de <strong>${allItems.length}</strong> frames`;
        gridEl.innerHTML = '';

        if (filteredItems.length === 0) {
          emptyEl.style.display = 'block';
          return;
        }
        emptyEl.style.display = 'none';

        const frag = document.createDocumentFragment();
        filteredItems.forEach((item, idx) => {
          const card = document.createElement('article');
          card.className = 'card';
          card.addEventListener('click', () => openModal(idx));

          const thumbWrap = document.createElement('div');
          thumbWrap.className = 'thumb-wrap';

          const img = document.createElement('img');
          img.loading = 'lazy';
          img.src = buildDataUrl(item.imagePngBase64);
          img.alt = item.algorithm || 'Fractal Jitter RNG';
          thumbWrap.appendChild(img);

          const badge = document.createElement('span');
          badge.className = 'badge-alg';
          badge.textContent = item.algorithm || 'Procedural';
          thumbWrap.appendChild(badge);

          const body = document.createElement('div');
          body.className = 'card-body';

          const meta = document.createElement('div');
          meta.className = 'card-meta';
          const seedPref = (item.seedHex || '').slice(0, 16) + ((item.seedHex || '').length > 16 ? '…' : '');
          meta.innerHTML = `<span class="seed-pref">${seedPref || '—'}</span><span class="jitter-pill">${Number(item.jitterMicros || 0).toFixed(1)} µs</span>`;

          const sub = document.createElement('div');
          sub.className = 'card-sub';
          const sign = Number(item.constantCImag || 0) >= 0 ? '+' : '';
          sub.innerHTML = `<span>C=${Number(item.constantCReal || 0).toFixed(3)}${sign}${Number(item.constantCImag || 0).toFixed(3)}i</span><span>${formatDate(item.timestamp)}</span>`;

          const swRow = document.createElement('div');
          swRow.className = 'swatches';
          const palette = Array.isArray(item.paletteHex) ? item.paletteHex.slice(0, 5) : [];
          palette.forEach(hex => swRow.appendChild(createSwatchElement(hex)));

          body.appendChild(meta);
          body.appendChild(sub);
          body.appendChild(swRow);

          card.appendChild(thumbWrap);
          card.appendChild(body);
          frag.appendChild(card);
        });

        gridEl.appendChild(frag);
      }

      function openModal(idx) {
        if (idx < 0 || idx >= filteredItems.length) return;
        currentIndex = idx;
        const item = filteredItems[idx];

        modalImg.src = buildDataUrl(item.imagePngBase64);
        modalAlgorithm.textContent = item.algorithm || '—';
        modalTimestamp.textContent = `${formatDate(item.timestamp)}  •  Frame ${idx + 1} / ${filteredItems.length}`;
        modalSeedHex.textContent = item.seedHex || '—';
        modalSeedU64.textContent = String(item.seedUInt64 ?? '—');
        modalJitter.textContent = `${Number(item.jitterMicros || 0).toFixed(2)} µs (pico ${Number(item.peakJitterMicros || 0).toFixed(1)} µs)`;
        modalEntropy.textContent = `${Number(item.rawShannonEntropy || 0).toFixed(3)} bits/byte`;
        const sign = Number(item.constantCImag || 0) >= 0 ? '+' : '';
        modalConstC.textContent = `${Number(item.constantCReal || 0).toFixed(5)} ${sign}${Number(item.constantCImag || 0).toFixed(5)}i`;
        modalIter.textContent = String(item.maxIterations ?? '—');
        modalZoom.textContent = `${Number(item.zoom || 1).toFixed(3)}×`;
        modalChaosDist.textContent = `Caos ${Number(item.chaosFactor || 0).toFixed(2)} | Dist ${Number(item.distortion || 0).toFixed(2)}`;
        modalPaletteInfo.textContent = `${item.colorPalette || '—'} (φ=${Number(item.colorPhase || 0).toFixed(2)})`;
        modalResolution.textContent = `${item.width || 0} × ${item.height || 0} px`;
        modalCenter.textContent = `(${Number(item.centerX || 0).toFixed(4)}, ${Number(item.centerY || 0).toFixed(4)})`;

        modalSwatches.innerHTML = '';
        (Array.isArray(item.paletteHex) ? item.paletteHex.slice(0, 5) : []).forEach(hex => {
          modalSwatches.appendChild(createSwatchElement(hex));
        });

        btnPrev.style.display = filteredItems.length > 1 ? 'block' : 'none';
        btnNext.style.display = filteredItems.length > 1 ? 'block' : 'none';
        modalEl.classList.add('open');
      }

      function closeModal() {
        modalEl.classList.remove('open');
        currentIndex = -1;
      }

      btnCloseModal.addEventListener('click', closeModal);
      modalEl.addEventListener('click', ev => { if (ev.target === modalEl) closeModal(); });
      btnPrev.addEventListener('click', () => {
        if (filteredItems.length <= 1) return;
        openModal((currentIndex - 1 + filteredItems.length) % filteredItems.length);
      });
      btnNext.addEventListener('click', () => {
        if (filteredItems.length <= 1) return;
        openModal((currentIndex + 1) % filteredItems.length);
      });

      document.addEventListener('keydown', ev => {
        if (!modalEl.classList.contains('open')) return;
        if (ev.key === 'Escape') closeModal();
        else if (ev.key === 'ArrowLeft') btnPrev.click();
        else if (ev.key === 'ArrowRight') btnNext.click();
      });

      btnCopySeed.addEventListener('click', () => {
        if (currentIndex < 0) return;
        copyText(filteredItems[currentIndex].seedHex, 'Seed Hex 256-bit');
      });

      btnDownloadPng.addEventListener('click', () => {
        if (currentIndex < 0) return;
        const item = filteredItems[currentIndex];
        const a = document.createElement('a');
        a.href = buildDataUrl(item.imagePngBase64);
        a.download = formatPngFilename(item);
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
        showToast('Download iniciado: ' + a.download);
      });

      btnExportJson.addEventListener('click', () => {
        const payload = {
          app: 'BDA Signal Radar — Galeria Jitter RNG',
          exportedAt: new Date().toISOString(),
          count: allItems.length,
          items: allItems
        };
        const blob = new Blob([JSON.stringify(payload, null, 2)], { type: 'application/json' });
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        const stamp = new Date().toISOString().replace(/[-:T]/g, '').slice(0, 14);
        a.href = url;
        a.download = `galeria_jitter_metadados_${stamp}.json`;
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
        setTimeout(() => URL.revokeObjectURL(url), 1000);
        showToast(`Metadados exportados (${allItems.length} frames).`);
      });

      btnImportJson.addEventListener('click', () => fileImportInput.click());
      fileImportInput.addEventListener('change', async ev => {
        const files = Array.from(ev.target.files || []);
        if (files.length === 0) return;

        const existingKeys = new Set(allItems.map(it => it.id || `${it.seedHex}_${it.timestamp}`));
        let added = 0;

        for (const file of files) {
          try {
            const text = await file.text();
            const parsed = JSON.parse(text);
            const incoming = Array.isArray(parsed) ? parsed : (Array.isArray(parsed.items) ? parsed.items : []);
            for (const item of incoming) {
              if (!item || typeof item !== 'object') continue;
              const key = item.id || `${item.seedHex || ''}_${item.timestamp || ''}`;
              if (existingKeys.has(key)) continue;
              existingKeys.add(key);
              allItems.push(item);
              added++;
            }
          } catch (err) {
            showToast('Erro ao importar ' + file.name);
          }
        }

        fileImportInput.value = '';
        rebuildAlgorithmFilter();
        applyFilters();
        showToast(added > 0 ? `${added} novo(s) frame(s) mesclado(s) à galeria!` : 'Nenhum frame novo encontrado (duplicados ignorados).');
      });

      filterAlgEl.addEventListener('change', applyFilters);
      searchSeedEl.addEventListener('input', applyFilters);

      // Hydrate initial embedded JSON dataset
      try {
        const raw = document.getElementById('gallery-data').textContent || '[]';
        const parsed = JSON.parse(raw);
        allItems = Array.isArray(parsed) ? parsed : [];
      } catch (_) {
        allItems = [];
      }

      rebuildAlgorithmFilter();
      applyFilters();
    })();
  </script>
</body>
</html>
""";
    }
}
