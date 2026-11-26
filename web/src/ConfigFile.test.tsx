import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/preact';
import { App } from './App';
import fileCheckSample from './api/setup-file-check.sample.json';
import fileSample from './api/setup-file.sample.json';
import savedSample from './api/setup-saved.sample.json';
import { advance, respond } from './screens.test-support';

// The expert editor at #/config: the whole switchboard.yaml as text, loaded once, checked by the runtime parser, saved byte for byte with
// the revision it was loaded at. The wizard keeps the first file (SAFE-06).

let fetchMock: Mock<typeof fetch>;

type Answer = () => Promise<Response>;

function serve({ file = () => respond(structuredClone(fileSample)), save = () => respond(structuredClone(savedSample)) }: { file?: Answer; save?: Answer } = {}) {
  fetchMock.mockImplementation((input, init) => {
    const url = String(input).split('?')[0];
    if (url === 'api/setup/file') return file();
    if (url === 'api/setup/file/validate' && init?.method === 'POST') return respond(structuredClone(fileCheckSample));
    if (url === 'api/setup/file/save' && init?.method === 'POST') return save();
    return respond({}, 404);
  });
}

function calls(url: string) {
  return fetchMock.mock.calls.filter(([input]) => String(input) === url);
}

function body(url: string, index = 0): unknown {
  return JSON.parse(String(calls(url)[index]?.[1]?.body));
}

function editor(): HTMLTextAreaElement {
  return screen.getByRole('textbox', { name: 'Treść switchboard.yaml' }) as HTMLTextAreaElement;
}

function button(name: string): HTMLButtonElement {
  return screen.getByRole('button', { name }) as HTMLButtonElement;
}

async function open() {
  window.location.hash = '#/config';
  render(<App lang="pl" />);
  await advance();
  await advance();
}

async function type(text: string) {
  fireEvent.input(editor(), { target: { value: text } });
  await advance();
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
  fetchMock = vi.fn<typeof fetch>();
  vi.stubGlobal('fetch', fetchMock);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.useRealTimers();
  window.location.hash = '';
});

describe('configuration file editor', () => {
  it('shows the file as text, offers a save only after an edit, and never reloads it while it is being edited', async () => {
    serve();
    await open();

    expect(editor().value).toBe(fileSample.text);
    expect(button('Zapisz').disabled).toBe(true);

    await type(`${fileSample.text}# edited\n`);
    await advance(10 * 60_000);

    expect(button('Zapisz').disabled).toBe(false);
    expect(editor().value).toBe(`${fileSample.text}# edited\n`);
    expect(calls('api/setup/file')).toHaveLength(1);
  });

  it('checks the text as typed and jumps to the line an issue points at', async () => {
    serve();
    await open();
    const lines = Array.from({ length: 210 }, (_, i) => (i === 203 ? '    rated_current_a: banana' : `k${i + 1}: ${i + 1}`));
    const typed = `${lines.join('\n')}\n`;
    await type(typed);

    fireEvent.click(button('Sprawdź'));
    await advance();

    expect(body('api/setup/file/validate')).toEqual({ text: typed });
    expect(document.querySelector('[data-notice]')?.getAttribute('data-notice')).toBe('invalid');
    expect(screen.getByText('devices[0].rated_current_a')).toBeTruthy();

    fireEvent.click(button('linia 204, kolumna 22'));
    // From the column the issue names to the end of its line: the offending value.
    const value = typed.indexOf('banana');
    expect([editor().selectionStart, editor().selectionEnd]).toEqual([value, value + 'banana'.length]);
  });

  it('saves the text with the revision it was loaded at and says where the previous version is', async () => {
    serve();
    await open();
    const edited = fileSample.text.replace('phases: 3', 'phases: 3  # trzy fazy');
    await type(edited);

    fireEvent.click(button('Zapisz'));
    await advance();

    expect(body('api/setup/file/save')).toEqual({ text: edited, baseRevision: fileSample.revision });
    expect(document.querySelector('[data-notice]')?.textContent).toContain(`Poprzednia wersja zachowana jako ${savedSample.backup}.`);
    expect(button('Zapisz').disabled).toBe(true);
    // The saved text's own issues are listed (the save answer carries none), so a warning it brought in is not hidden.
    expect(body('api/setup/file/validate')).toEqual({ text: edited });
    expect(screen.getByText('devices[0].rated_current_a')).toBeTruthy();

    // The next save goes from the revision the add-on answered, not the one first loaded.
    await type(`${edited}# again\n`);
    fireEvent.click(button('Zapisz'));
    await advance();
    expect(body('api/setup/file/save', 1)).toMatchObject({ baseRevision: savedSample.revision });
  });

  it('keeps the text and lists the errors when the save is refused', async () => {
    serve({ save: () => respond({ code: 'invalid', issues: structuredClone(fileCheckSample).issues, currentRevision: null }, 422) });
    await open();
    await type('connection: [\n');

    fireEvent.click(button('Zapisz'));
    await advance();

    expect(document.querySelector('[data-notice]')?.getAttribute('data-notice')).toBe('refused');
    expect(screen.getByText('devices[0].rated_current_a')).toBeTruthy();
    expect(editor().value).toBe('connection: [\n');
  });

  it('on a conflict keeps the text until the file is loaded from disk again', async () => {
    let loads = 0;
    serve({
      file: () => respond({ ...structuredClone(fileSample), text: loads++ === 0 ? fileSample.text : 'schema_version: 1\n# from the wizard\n', revision: `R${loads}` }),
      save: () => respond({ code: 'revision_conflict', issues: [], currentRevision: 'R9' }, 409),
    });
    await open();
    await type('mine: 1\n');

    fireEvent.click(button('Zapisz'));
    await advance();
    expect(document.querySelector('[data-notice]')?.getAttribute('data-notice')).toBe('conflict');
    await type('mine: 2\n');
    expect(editor().value).toBe('mine: 2\n');

    fireEvent.click(button('Wczytaj plik z dysku'));
    await advance();
    await advance();
    expect(editor().value).toBe('schema_version: 1\n# from the wizard\n');
  });

  it('sends a missing file to the wizard and offers no editor', async () => {
    serve({ file: () => respond({ exists: false, text: null, revision: null, problem: null, issues: [] }) });
    await open();

    expect(screen.queryByRole('textbox')).toBeNull();
    expect(screen.getByRole('link', { name: 'Otwórz kreator' }).getAttribute('href')).toBe('#/setup');
  });
});
