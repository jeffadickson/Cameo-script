// Cameo syntax and save-time diagnostics via the `cameo` CLI.
const path = require('path');
const { execFile } = require('child_process');

/** Maps a one-based UTF-8 byte column to VS Code's zero-based UTF-16 position. */
function utf16Column(line, column) {
  let remaining = column - 1;
  let offset = 0;
  for (const character of line) {
    const width = Buffer.byteLength(character, 'utf8');
    // A byte inside a character points to that character, never half a surrogate pair.
    if (remaining < width) break;
    remaining -= width;
    offset += character.length;
  }
  return offset;
}

/** Run the Cameo checker on saved file contents, publishing only the current request. */
function registerCameoDiagnostics(context, vscode, run = execFile) {
  const diagnostics = vscode.languages.createDiagnosticCollection('cameo');
  const pending = new Map();
  const isCameoFile = (document) => document.languageId === 'cameo' && document.uri.scheme === 'file';
  const invalidate = (document) => {
    if (!isCameoFile(document)) return;
    pending.delete(document.uri.toString());
    diagnostics.delete(document.uri);
  };
  const check = (document) => {
    if (!isCameoFile(document)) return;
    invalidate(document);
    const config = vscode.workspace.getConfiguration('cameo');
    if (!vscode.workspace.isTrusted || !config.get('checkOnSave') || document.isDirty) return;
    const file = document.uri.fsPath;
    const directory = path.dirname(file);
    const executable = config.get('path') || 'cameo';
    const key = document.uri.toString();
    const request = { version: document.version };
    pending.set(key, request);

    run(executable, ['check', '--json', file], { cwd: directory, timeout: 30000, windowsHide: true }, (error, stdout) => {
      if (pending.get(key) !== request) return;
      pending.delete(key);
      if (!isCameoFile(document) || document.version !== request.version || document.isDirty) return;
      if (error?.code === 'ENOENT') {
        vscode.window.showWarningMessage(`cameo was not found (setting "cameo.path" is "${executable}").`);
        return;
      }
      // Exit 1 can be an ordinary check failure. The JSON response carries the diagnostics.
      let response;
      try { response = JSON.parse(String(stdout)); }
      catch (err) {
        if (err instanceof SyntaxError) return;
        throw err;
      }
      if (!Array.isArray(response)) return;
      const items = [];
      for (const entry of response) {
        if (!entry || typeof entry.file !== 'string' || path.resolve(directory, entry.file) !== path.resolve(file)
          || !Number.isSafeInteger(entry.line) || entry.line < 1 || entry.line > document.lineCount
          || !Number.isSafeInteger(entry.column) || entry.column < 1 || typeof entry.message !== 'string') continue;
        const line = entry.line - 1;
        const text = document.lineAt(line).text;
        const offset = utf16Column(text, entry.column);
        const word = /^[A-Za-z_0-9]+/.exec(text.slice(offset));
        const end = word ? offset + word[0].length : text.length;
        const item = new vscode.Diagnostic(
          new vscode.Range(new vscode.Position(line, offset), new vscode.Position(line, end)),
          entry.message, entry.warning === true ? vscode.DiagnosticSeverity.Warning : vscode.DiagnosticSeverity.Error);
        item.source = 'cameo';
        if (typeof entry.code === 'string') item.code = entry.code;
        items.push(item);
      }
      diagnostics.set(document.uri, items);
    });
  };

  context.subscriptions.push(diagnostics, { dispose: () => pending.clear() });
  context.subscriptions.push(vscode.workspace.onDidOpenTextDocument(check),
    vscode.workspace.onDidSaveTextDocument(check), vscode.workspace.onDidCloseTextDocument(invalidate),
    vscode.workspace.onDidChangeTextDocument(({ document, contentChanges }) => {
      if (contentChanges.length > 0) invalidate(document);
    }), vscode.workspace.onDidGrantWorkspaceTrust(() => vscode.workspace.textDocuments.forEach(check)));
  vscode.workspace.textDocuments.forEach(check);
}

/** Lightweight zero-dependency JSON-RPC 2.0 client over stdio for `cameo lsp`. */
function registerCameoLsp(context, vscode, spawnFn = require('child_process').spawn) {
  const config = vscode.workspace.getConfiguration('cameo');
  if (!vscode.workspace.isTrusted || config.get('enableLsp') === false) return null;
  const executable = config.get('path') || 'cameo';
  const child = spawnFn(executable, ['lsp'], { stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
  const issues = vscode.languages.createDiagnosticCollection('cameo-config');
  context.subscriptions.push(issues);
  let nextId = 1;
  const pending = new Map();
  let buffer = Buffer.alloc(0);

  const send = (payload) => {
    if (!child.stdin || child.stdin.destroyed) return;
    const body = Buffer.from(JSON.stringify(payload), 'utf8');
    child.stdin.write(`Content-Length: ${body.length}\r\n\r\n`);
    child.stdin.write(body);
  };
  const request = (method, params) => new Promise((resolve) => {
    const id = nextId++;
    pending.set(id, resolve);
    send({ jsonrpc: '2.0', id, method, params });
  });
  const notify = (method, params) => send({ jsonrpc: '2.0', method, params });

  child.stdout.on('data', (chunk) => {
    buffer = Buffer.concat([buffer, chunk]);
    while (true) {
      const headerEnd = buffer.indexOf('\r\n\r\n');
      if (headerEnd < 0) break;
      const header = buffer.slice(0, headerEnd).toString('ascii');
      const m = /Content-Length:\s*(\d+)/i.exec(header);
      if (!m) { buffer = buffer.slice(headerEnd + 4); continue; }
      const len = Number(m[1]);
      if (buffer.length < headerEnd + 4 + len) break;
      const body = buffer.slice(headerEnd + 4, headerEnd + 4 + len).toString('utf8');
      buffer = buffer.slice(headerEnd + 4 + len);
      try {
        const msg = JSON.parse(body);
        if (msg.method === 'textDocument/publishDiagnostics' && /\.(cameot|config\.json)$/i.test(msg.params.uri)) {
          const uri = vscode.Uri.parse(msg.params.uri);
          const items = msg.params.diagnostics.map(({ range, message }) => {
            const span = new vscode.Range(range.start.line, range.start.character, range.end.line, range.end.character);
            return new vscode.Diagnostic(span, message, vscode.DiagnosticSeverity.Error);
          });
          issues.set(uri, items);
        }
        if (msg.id != null && pending.has(msg.id)) {
          const fn = pending.get(msg.id);
          pending.delete(msg.id);
          fn(msg.result ?? null);
        }
      } catch { /* ignore malformed frame */ }
    }
  });
  child.on('error', () => { for (const fn of pending.values()) fn(null); pending.clear(); });

  request('initialize', { processId: process.pid, rootUri: null, capabilities: {} })
    .then(() => notify('initialized', {}));

  const selector = { language: 'cameo', scheme: 'file' };
  const authoring = [selector, { language: 'cameot', scheme: 'file' }];
  // Use VS Code's native JSON editing features while adding Cameo schema diagnostics.
  const accepts = doc => ['cameo', 'cameot'].includes(doc.languageId) ||
    (doc.languageId === 'json' && doc.uri.fsPath.endsWith('.config.json'));
  const syncDoc = (doc) => {
    if (!accepts(doc) || doc.uri.scheme !== 'file') return;
    notify('textDocument/didOpen', { textDocument: { uri: doc.uri.toString(), languageId: doc.languageId, version: doc.version, text: doc.getText() } });
  };
  context.subscriptions.push(
    vscode.workspace.onDidOpenTextDocument(syncDoc),
    vscode.workspace.onDidChangeTextDocument(({ document }) => {
      if (!accepts(document) || document.uri.scheme !== 'file') return;
      notify('textDocument/didChange', { textDocument: { uri: document.uri.toString(), version: document.version }, contentChanges: [{ text: document.getText() }] });
    }),
    vscode.workspace.onDidCloseTextDocument((document) => {
      if (!accepts(document) || document.uri.scheme !== 'file') return;
      notify('textDocument/didClose', { textDocument: { uri: document.uri.toString() } });
    }),
    vscode.languages.registerHoverProvider(selector, {
      async provideHover(doc, pos) {
        const res = await request('textDocument/hover', { textDocument: { uri: doc.uri.toString() }, position: { line: pos.line, character: pos.character } });
        return res?.contents?.value ? new vscode.Hover(new vscode.MarkdownString(res.contents.value)) : null;
      }
    }),
    vscode.languages.registerDefinitionProvider(authoring, {
      async provideDefinition(doc, pos) {
        const res = await request('textDocument/definition', { textDocument: { uri: doc.uri.toString() }, position: { line: pos.line, character: pos.character } });
        if (!res?.range) return null;
        return new vscode.Location(vscode.Uri.parse(res.uri), new vscode.Range(res.range.start.line, res.range.start.character, res.range.end.line, res.range.end.character));
      }
    }),
    vscode.languages.registerCompletionItemProvider(authoring, {
      async provideCompletionItems(doc, pos) {
        const res = await request('textDocument/completion', { textDocument: { uri: doc.uri.toString() }, position: { line: pos.line, character: pos.character } });
        if (!Array.isArray(res)) return [];
        return res.map((it) => completionItem(vscode, it));
      }
    }, '.'),
    vscode.languages.registerDocumentFormattingEditProvider(selector, {
      async provideDocumentFormattingEdits(doc) {
        const res = await request('textDocument/formatting', { textDocument: { uri: doc.uri.toString() } });
        if (!Array.isArray(res)) return [];
        return res.map((ed) => vscode.TextEdit.replace(
          new vscode.Range(ed.range.start.line, ed.range.start.character, ed.range.end.line, ed.range.end.character),
          ed.newText));
      }
    }),
    { dispose: () => { try { notify('exit', {}); child.kill(); } catch {} } }
  );
  vscode.workspace.textDocuments.forEach(syncDoc);
  return child;
}

/** Preserve the full replacement range for dotted namespace completion. */
function completionItem(vscode, entry) {
  // LSP completion kinds are one-based, VS Code kinds are zero-based.
  const item = new vscode.CompletionItem(entry.label, entry.kind ? entry.kind - 1 : undefined);
  if (entry.detail) item.detail = entry.detail;
  if (entry.textEdit?.range) {
    const { start, end } = entry.textEdit.range;
    item.range = new vscode.Range(start.line, start.character, end.line, end.character);
    item.insertText = entry.textEdit.newText;
  }
  return item;
}

/** A saved template and its adjacent contract and sample form a reproducible preview. */
function previewArgs(file, locale) {
  const base = file.replace(/(?:\.(?:csharp|browser))?\.cameot$/i, '');
  return ['template', 'preview', file, base + '.schema.json', base + '.config.json', '--locale', locale];
}

function registerPreview(context, vscode, run = execFile) {
  context.subscriptions.push(vscode.commands.registerCommand('cameo.previewTemplate', async () => {
    const doc = vscode.window.activeTextEditor?.document;
    if (!vscode.workspace.isTrusted || doc?.languageId !== 'cameot' || doc.uri.scheme !== 'file' || doc.isDirty)
      return vscode.window.showErrorMessage('Open a saved .cameot file in a trusted workspace.');
    const locale = await vscode.window.showQuickPick(['invariant', 'en-US', 'de-DE', 'fr-FR', 'es-ES', 'it-IT', 'pl-PL', 'ru-RU', 'ja-JP', 'ar-EG'], { title: 'Preview locale' });
    if (!locale) return;
    const cli = vscode.workspace.getConfiguration('cameo').get('path') || 'cameo';
    try {
      const content = await new Promise((resolve, reject) =>
        run(cli, previewArgs(doc.uri.fsPath, locale), { windowsHide: true, maxBuffer: 16777216 },
          (error, stdout, stderr) => error ? reject(new Error(stderr || error.message)) : resolve(stdout)));
      // Show raw output. Rendering author-supplied HTML in a webview is unnecessary here.
      const view = await vscode.workspace.openTextDocument({ content, language: 'plaintext' });
      await vscode.window.showTextDocument(view, { viewColumn: vscode.ViewColumn.Beside, preview: true });
    } catch (error) {
      vscode.window.showErrorMessage(String(error.message));
    }
  }));
}

function activate(context) {
  const vscode = require('vscode');
  registerCameoDiagnostics(context, vscode);
  registerCameoLsp(context, vscode);
  registerPreview(context, vscode);
}

function deactivate() {}

module.exports = { activate, deactivate, previewArgs, registerPreview, registerCameoDiagnostics, registerCameoLsp, utf16Column, completionItem };
