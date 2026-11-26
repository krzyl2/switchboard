import { useEffect, useRef, useState } from 'preact/hooks';
import { fetchFile, issueLine, saveFile, validateFile, type FileView, type SaveOutcome, type SetupIssue } from './api/setup';
import { fill, useT } from './i18n';
import { StateLabel } from './ui';
import './configFile.css';

// The expert editor (#/config): the whole switchboard.yaml as text, loaded once (no poll ever replaces what is being typed), checked by
// the runtime parser and saved byte for byte with the revision it was loaded at. Only an existing, readable file is edited here; the
// first file comes from the wizard (SAFE-06).

type Load = { kind: 'loading' } | { kind: 'unavailable' } | { kind: 'ready'; file: FileView };

type Notice =
  | { kind: 'valid' }
  | { kind: 'invalid' }
  | { kind: 'refused' }
  | { kind: 'conflict' }
  | { kind: 'saved'; reloaded: boolean; backup: string | null }
  | { kind: 'failed' };

/** Selects line `line` of the textarea and scrolls it into view. */
function goToLine(area: HTMLTextAreaElement, line: number, column: number): void {
  const lines = area.value.split('\n');
  const index = Math.min(line, lines.length) - 1;
  const start = lines.slice(0, index).reduce((sum, l) => sum + l.length + 1, 0);
  const length = lines[index]?.length ?? 0;
  area.focus();
  area.setSelectionRange(start + Math.min(column - 1, length), start + length);
  const lineHeight = Number.parseFloat(getComputedStyle(area).lineHeight);
  if (Number.isFinite(lineHeight)) area.scrollTop = Math.max(0, (index - 3) * lineHeight);
}

function IssueList({ issues, onLine }: { issues: SetupIssue[]; onLine: (line: number, column: number) => void }) {
  const t = useT();
  if (issues.length === 0) return null;
  return (
    <section class="card" aria-labelledby="config-file-issues">
      <h2 id="config-file-issues">{t['configFile.issues']}</h2>
      <ul class="config-file-issues">
        {issues.map((issue, i) => {
          const at = issueLine(issue);
          return (
            <li key={i} data-severity={issue.severity}>
              <StateLabel tone={issue.severity === 'error' ? 'crit' : 'warn'} label={issue.severity === 'error' ? t['configFile.error'] : t['configFile.warning']} />{' '}
              {at !== null && (
                <button type="button" class="linkbutton" onClick={() => onLine(at.line, at.column)}>
                  {fill(t['configFile.line'], { line: String(at.line), column: String(at.column) })}
                </button>
              )}{' '}
              {issue.documentPath !== null && <span class="mono">{issue.documentPath}</span>}
              <span class="sub">{issue.message}</span>
            </li>
          );
        })}
      </ul>
    </section>
  );
}

function NoticeLine({ notice }: { notice: Notice }) {
  const t = useT();
  switch (notice.kind) {
    case 'valid':
      return <StateLabel tone="ok" label={t['configFile.valid']} />;
    case 'invalid':
      return <StateLabel tone="crit" label={t['configFile.invalid']} />;
    case 'refused':
      return <StateLabel tone="crit" label={t['configFile.refused']} />;
    case 'conflict':
      return <StateLabel tone="crit" label={t['configFile.conflict']} />;
    case 'failed':
      return <StateLabel tone="crit" label={t['configFile.failed']} />;
    case 'saved':
      return (
        <>
          <StateLabel tone={notice.reloaded ? 'ok' : 'warn'} label={notice.reloaded ? t['configFile.saved'] : t['configFile.savedNotReloaded']} />
          {notice.backup !== null && (
            <span class="sub">
              {fill(t['configFile.backup'], { file: notice.backup })}
            </span>
          )}
        </>
      );
  }
}

export function ConfigFilePage() {
  const t = useT();
  const [load, setLoad] = useState<Load>({ kind: 'loading' });
  const [draft, setDraft] = useState('');
  const [issues, setIssues] = useState<SetupIssue[]>([]);
  const [notice, setNotice] = useState<Notice | null>(null);
  const [busy, setBusy] = useState(false);
  const area = useRef<HTMLTextAreaElement>(null);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    setLoad({ kind: 'loading' });
    fetchFile(controller.signal)
      .then((file) => {
        setLoad({ kind: 'ready', file });
        setDraft(file.text ?? '');
        setIssues(file.issues);
        setNotice(null);
      })
      .catch(() => {
        if (!controller.signal.aborted) setLoad({ kind: 'unavailable' });
      });
    return () => controller.abort();
  }, [attempt]);

  if (load.kind === 'loading') return <p class="updated">{t['configFile.loading']}</p>;
  if (load.kind === 'unavailable') {
    return (
      <div class="card" role="alert">
        <p class="unavailable">
          <StateLabel tone="crit" label={t['configFile.unavailable']} />
        </p>
        <button type="button" class="log-button" onClick={() => setAttempt((n) => n + 1)}>
          {t['configFile.retry']}
        </button>
      </div>
    );
  }

  const file = load.file;
  const dirty = file.text !== null && draft !== file.text;

  const check = async () => {
    setBusy(true);
    try {
      const result = await validateFile(draft);
      setIssues(result.issues);
      setNotice({ kind: result.valid ? 'valid' : 'invalid' });
    } catch {
      setNotice({ kind: 'failed' });
    } finally {
      setBusy(false);
    }
  };

  const save = async () => {
    setBusy(true);
    try {
      const outcome: SaveOutcome = await saveFile(draft, file.revision);
      if (outcome.kind === 'saved') {
        setLoad({ kind: 'ready', file: { ...file, text: draft, revision: outcome.revision } });
        setNotice({ kind: 'saved', reloaded: outcome.reloaded, backup: outcome.backup });
        // The save answer carries no warnings: ask for the saved text's own, so a warning it brought in is not hidden behind "saved".
        try {
          setIssues((await validateFile(draft)).issues);
        } catch {
          setIssues([]);
        }
      } else if (outcome.kind === 'refused') {
        setIssues(outcome.issues);
        setNotice({ kind: 'refused' });
      } else {
        setNotice({ kind: 'conflict' });
      }
    } catch {
      setNotice({ kind: 'failed' });
    } finally {
      setBusy(false);
    }
  };

  return (
    <>
      <section class="card" aria-labelledby="config-file-title">
        <h1 id="config-file-title">{t['configFile.title']}</h1>
        <p class="sub">{t['configFile.lead']}</p>
      </section>
      {file.text === null ? (
        <div class="card" role="status">
          <p>{file.exists ? fill(t['configFile.unreadable'], { problem: file.problem ?? '?' }) : t['configFile.missing']}</p>
          <a class="log-button" href="#/setup">
            {t['configFile.toWizard']}
          </a>
        </div>
      ) : (
        <section class="card config-file">
          <textarea
            ref={area}
            class="config-file-text mono"
            aria-label={t['configFile.editorLabel']}
            spellcheck={false}
            autocomplete="off"
            wrap="off"
            value={draft}
            onInput={(e) => {
              setDraft(e.currentTarget.value);
              // A verdict on the text before this keystroke no longer holds; a conflict does, until the file is loaded again.
              setNotice((n) => (n?.kind === 'conflict' ? n : null));
            }}
          />
          <div class="config-file-actions">
            <button type="button" class="log-button" disabled={busy} onClick={check}>
              {t['configFile.check']}
            </button>
            <button type="button" class="log-button" disabled={busy || !dirty} onClick={save}>
              {t['configFile.save']}
            </button>
            {dirty && (
              <button type="button" class="log-button" disabled={busy} onClick={() => setDraft(file.text ?? '')}>
                {t['configFile.discard']}
              </button>
            )}
            {notice?.kind === 'conflict' && (
              <button type="button" class="log-button" disabled={busy} onClick={() => setAttempt((n) => n + 1)}>
                {t['configFile.reload']}
              </button>
            )}
            {busy && <span class="sub">{t['configFile.busy']}</span>}
            {!busy && dirty && notice === null && <span class="sub">{t['configFile.unsaved']}</span>}
          </div>
          {notice !== null && (
            <p class="config-file-notice" role="status" data-notice={notice.kind}>
              <NoticeLine notice={notice} />
            </p>
          )}
        </section>
      )}
      <IssueList issues={issues} onLine={(line, column) => area.current && goToLine(area.current, line, column)} />
    </>
  );
}
