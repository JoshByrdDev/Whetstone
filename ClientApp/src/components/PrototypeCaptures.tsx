import { useCallback, useEffect, useState } from 'react';
import * as api from '../api/tickets';
import type { PrototypeCaptures as Captures, PrototypeScreen } from '../api/tickets';
import { useShotLightbox } from './ShotLightbox';

const STATUS_LABEL: Record<PrototypeScreen['status'], string> = {
  queued: 'Waiting',
  capturing: 'Being taken…',
  done: 'Taken',
  failed: 'Not taken',
};

/**
 * The board's screenshots of a ticket's prototype - what the fleet reads in place of a prototype
 * it may not open. Two kinds: the links in the ticket, each as it first loads; and screens a phase
 * (or the owner, here) asked for by what they show, which a browser-only agent of the board's
 * finds and photographs. Renders nothing for a project with no prototype hosts, or a ticket with
 * neither kind and no way to ask.
 */
export function PrototypeCaptures({ ticketId }: { ticketId: number }) {
  const [data, setData] = useState<Captures | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [asking, setAsking] = useState(false);
  const [name, setName] = useState('');
  const [what, setWhat] = useState('');

  const load = useCallback(() => {
    api.getPrototypeCaptures(ticketId).then(setData).catch(() => setData(null));
  }, [ticketId]);
  useEffect(load, [load]);

  // A screen being taken settles in a few minutes; the drawer follows it until it does.
  const taking = (data?.screens ?? []).some(s => s.status === 'queued' || s.status === 'capturing');
  useEffect(() => {
    if (!taking) return;
    const t = window.setInterval(load, 5000);
    return () => window.clearInterval(t);
  }, [taking, load]);

  const linkShots = (data?.captures ?? []).filter(c => c.imageUrl);
  const screenShots = (data?.screens ?? []).filter(s => s.imageUrl);
  const shots = [
    ...linkShots.map(c => ({ caption: `${c.title ? c.title + ' - ' : ''}${c.url}`, imageUrl: c.imageUrl! })),
    ...screenShots.map(s => ({ caption: `${s.name}${s.caption ? ' - ' + s.caption : ''}`, imageUrl: s.imageUrl! })),
  ].map((s, i) => ({ order: i, ...s }));
  const { open, lightbox } = useShotLightbox(shots);

  if (!data?.enabled) return null;
  // A board not yet restarted onto screens answers without them.
  const screens = data.screens ?? [];
  if (data.captures.length === 0 && screens.length === 0 && !data.screensOn) return null;
  const failed = data.captures.filter(c => !c.imageUrl);
  const pendingOrFailed = screens.filter(s => !s.imageUrl);

  const again = async () => {
    setBusy(true); setError(null);
    try { setData(await api.capturePrototypes(ticketId)); }
    catch (e) { setError((e as Error).message); }
    finally { setBusy(false); }
  };

  const ask = async (screens: { name: string; what: string }[], retake = false) => {
    setBusy(true); setError(null);
    try {
      setData(await api.requestPrototypeScreens(ticketId, screens, retake));
      setName(''); setWhat(''); setAsking(false);
    }
    catch (e) { setError((e as Error).message); }
    finally { setBusy(false); }
  };

  return (
    <div>
      <div className="flex items-center gap-2 mb-2.5 min-w-0">
        <div className="text-[11px] font-semibold uppercase tracking-[calc(var(--w-track)*0.1em)] text-gray-500 min-w-0">
          Prototype screenshots
          <span className="normal-case tracking-normal text-gray-600"> · taken by the board, read by every phase</span>
        </div>
        {data.screensOn && (
          <button
            type="button"
            disabled={busy}
            onClick={() => setAsking(a => !a)}
            className="orbit-tap ml-auto shrink-0 text-[11px] px-2 py-0.5 rounded border border-hair text-gray-400 hover:text-gray-200 disabled:opacity-40"
          >
            Ask for a screen
          </button>
        )}
        {data.captures.length > 0 && (
          <button
            type="button"
            disabled={busy}
            onClick={again}
            className={`orbit-tap ${data.screensOn ? '' : 'ml-auto'} shrink-0 text-[11px] px-2 py-0.5 rounded border border-hair text-gray-400 hover:text-gray-200 disabled:opacity-40`}
          >
            {busy ? 'Capturing…' : 'Capture links again'}
          </button>
        )}
      </div>

      {asking && (
        <form
          className="orbit-swap mb-3 flex flex-col gap-2 rounded-lg border border-hair bg-gray-900/40 p-2.5"
          onSubmit={e => { e.preventDefault(); if (name.trim() && what.trim()) ask([{ name: name.trim(), what: what.trim() }]); }}
        >
          <input
            value={name}
            onChange={e => setName(e.target.value)}
            placeholder="A short name - e.g. Plan details, Agreements tab"
            className="min-w-0 rounded border border-hair bg-black/30 px-2 py-1 text-[12.5px] text-gray-200"
          />
          <textarea
            value={what}
            onChange={e => setWhat(e.target.value)}
            rows={2}
            placeholder="What it shows and how a person gets there: which area, which record or state, which demo user"
            className="min-w-0 rounded border border-hair bg-black/30 px-2 py-1 text-[12.5px] text-gray-200"
          />
          <div className="flex items-center gap-2">
            <span className="text-[11.5px] text-gray-500 min-w-0">A browser-only agent finds it on the prototype and photographs it - a few minutes.</span>
            <button
              type="submit"
              disabled={busy || !name.trim() || !what.trim()}
              className="orbit-tap ml-auto shrink-0 text-[11px] px-2 py-0.5 rounded border border-hair text-gray-300 hover:text-gray-100 disabled:opacity-40"
            >
              Take it
            </button>
          </div>
        </form>
      )}

      {shots.length > 0 && (
        <div className="grid grid-cols-1 sm:grid-cols-3 gap-3">
          {linkShots.map((c, i) => (
            <figure key={c.url} className="flex flex-col gap-1.5 min-w-0">
              <button
                type="button"
                onClick={() => open(i)}
                title="Open full screenshot"
                className="orbit-pick block rounded-lg border border-hair bg-black/40 overflow-hidden hover:border-gray-600 cursor-zoom-in"
              >
                <img src={c.imageUrl!} alt={c.title || c.url} loading="lazy" className="w-full h-32 object-cover object-top" />
              </button>
              <figcaption className="text-[12px] leading-snug text-gray-400 min-w-0">
                <span className="block truncate" title={c.url}>{c.linkText || c.title || c.url}</span>
                <span className="block text-gray-600">in {c.foundIn}</span>
              </figcaption>
            </figure>
          ))}
          {screenShots.map((s, j) => (
            <figure key={s.id} className="flex flex-col gap-1.5 min-w-0">
              <button
                type="button"
                onClick={() => open(linkShots.length + j)}
                title={s.caption ?? 'Open full screenshot'}
                className="orbit-pick block rounded-lg border border-hair bg-black/40 overflow-hidden hover:border-gray-600 cursor-zoom-in"
              >
                <img src={s.imageUrl!} alt={s.name} loading="lazy" className="w-full h-32 object-cover object-top" />
              </button>
              <figcaption className="text-[12px] leading-snug text-gray-400 min-w-0">
                <span className="block truncate" title={s.what}>{s.name}</span>
                <span className="block text-gray-600 truncate" title={s.caption ?? undefined}>asked by {s.requestedBy}</span>
              </figcaption>
            </figure>
          ))}
        </div>
      )}

      {pendingOrFailed.length > 0 && (
        <ul className="mt-2.5 space-y-1 text-[12.5px] leading-snug">
          {pendingOrFailed.map(s => (
            <li key={s.id} className="flex items-baseline gap-2 min-w-0">
              <span className={s.status === 'failed' ? 'text-amber-300/90 shrink-0' : 'text-gray-500 shrink-0'}>{STATUS_LABEL[s.status]}</span>
              <span className="text-gray-300 min-w-0 truncate" title={s.what}>{s.name}</span>
              {s.error && <span className="text-amber-100/70 min-w-0 truncate" title={s.error}>{s.error}</span>}
              {s.status === 'failed' && (
                <button
                  type="button"
                  disabled={busy}
                  onClick={() => ask([{ name: s.name, what: s.what }], true)}
                  className="orbit-tap ml-auto shrink-0 text-[11px] px-2 py-0.5 rounded border border-hair text-gray-400 hover:text-gray-200 disabled:opacity-40"
                >
                  Try again
                </button>
              )}
            </li>
          ))}
        </ul>
      )}

      {failed.length > 0 && (
        <ul className="mt-2.5 rounded-lg border border-amber-900/50 bg-amber-950/10 px-3 py-2 text-[12.5px] leading-snug text-amber-200/90 space-y-1">
          {failed.map(c => (
            <li key={c.url} className="min-w-0">
              <span className="font-mono break-all">{c.url}</span>
              <span className="text-amber-100/70"> (in {c.foundIn}): {c.error}</span>
            </li>
          ))}
          <li className="text-amber-100/60">
            {data.screensOn
              ? 'A run that needs these asks the board for the screens instead; it blocks and asks you only if that fails.'
              : 'Nobody on the fleet can see these, so a run that needs them blocks and asks for screenshots.'}
          </li>
        </ul>
      )}
      {data.unavailable && <p className="mt-1.5 text-[11.5px] text-gray-500">This machine cannot capture: {data.unavailable}</p>}
      {data.screensUnavailable && <p className="mt-1.5 text-[11.5px] text-gray-500">Screens cannot be taken: {data.screensUnavailable}</p>}
      {error && <p className="mt-1.5 text-[11.5px] text-rose-300">{error}</p>}
      {lightbox}
    </div>
  );
}
