import { useEffect } from 'react';
import { createPortal } from 'react-dom';
import { useVeil } from '../hooks/useVeil';
import { UnitReport } from './UnitReport';

/**
 * A feature branch's report, opened over the page from any ticket on the feature or from its
 * whole-feature review: one Classroom document over all the feature's tickets, ruled against the
 * story the branch is for. The same report a slice gets on the Steward page, for a project that
 * delivers by pull request and merges a feature's tickets into its branch.
 *
 * Rendered only while open, as `useVeil` needs.
 */
export function FeatureReportModal({ project, feature, onClose }: {
  project: string; feature: string; onClose: () => void;
}) {
  const { fx, dismiss } = useVeil(onClose);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') dismiss(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [dismiss]);

  return createPortal(
    <div className="orbit-veil fixed inset-0 z-50 flex items-start justify-center p-4 max-sm:p-0" data-fx={fx}>
      <div className="orbit-dim absolute inset-0 bg-black/70" onClick={dismiss} />
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby="feature-report-title"
        className="orbit-modal relative w-full max-w-6xl max-h-full flex flex-col overflow-hidden"
      >
        <div className="flex items-center gap-3 px-5 py-3 border-b border-hair bg-panel">
          <h2 id="feature-report-title" className="min-w-0 flex-1 truncate text-sm font-semibold text-gray-200 tracking-wide">
            Feature report <span className="font-mono font-normal text-gray-400">{feature}</span>
          </h2>
          <button onClick={dismiss} className="text-sm text-gray-400 hover:text-gray-200 transition-colors">Close</button>
        </div>
        <div className="min-h-0 overflow-auto">
          <UnitReport project={project} unit={0} title={feature} feature={feature} />
        </div>
      </div>
    </div>,
    document.body,
  );
}
