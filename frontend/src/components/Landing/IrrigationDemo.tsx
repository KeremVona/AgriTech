import { useEffect, useMemo, useState } from 'react';
import { usePlayOnView } from '../../hooks/usePlayOnView.ts';

/** Two illustrative days of soil moisture (% volume), starting 06:00 day 1, hourly. */
const HOURS = 48;
const FULL = 22;
const REFILL = 16;
const START = 23.5;
const VALVE_HOURS = 2;

function buildSeries() {
  const points: number[] = [START];
  let moisture = START;
  let valveFrom = -1;
  for (let hour = 0; hour < HOURS; hour += 1) {
    const clock = (6 + hour) % 24;
    // Crop water use follows the sun (06:00–20:00), almost nothing at night.
    const use = clock >= 6 && clock < 20 ? 0.56 * Math.sin((Math.PI * (clock - 6 + 0.5)) / 14) : 0.02;
    if (valveFrom < 0 && moisture <= REFILL) valveFrom = hour;
    const watering = valveFrom >= 0 && hour < valveFrom + VALVE_HOURS ? 3.4 : 0;
    moisture = Math.min(FULL + 1, moisture - use + watering);
    points.push(moisture);
  }
  return { points, valveFrom };
}

const { points: SERIES, valveFrom: VALVE_FROM } = buildSeries();
const W = 640;
const H = 250;
const PAD = { left: 52, right: 14, top: 18, bottom: 34 };
const Y_MIN = 10;
const Y_MAX = 26;
const x = (hour: number) => PAD.left + (hour / HOURS) * (W - PAD.left - PAD.right);
const y = (value: number) => PAD.top + ((Y_MAX - value) / (Y_MAX - Y_MIN)) * (H - PAD.top - PAD.bottom);
const DURATION_MS = 7000;

function moistureAt(hour: number): number {
  const i = Math.min(HOURS - 1, Math.floor(hour));
  return SERIES[i] + (SERIES[i + 1] - SERIES[i]) * (hour - i);
}

function caption(hour: number): { title: string; body: string } {
  const clock = (6 + Math.floor(hour)) % 24;
  if (hour >= VALVE_FROM && hour < VALVE_FROM + VALVE_HOURS) return { title: 'Refill point reached', body: 'The valve opens on its own and logs the run.' };
  if (hour >= VALVE_FROM + VALVE_HOURS) return { title: 'Back to comfortable', body: 'Watered once, only as much as the roots needed.' };
  if (clock >= 20 || clock < 6) return { title: 'Night', body: 'The crop barely uses water, so the line stays flat.' };
  return { title: 'Sun is up', body: 'The crop drinks and the soil slowly dries.' };
}

/**
 * Landing demo for "Water only when the soil asks": an animated two-day moisture chart where the valve opens
 * at the refill line. Plays once when scrolled into view; "Replay" runs it again. Reduced motion shows the full chart.
 */
export function IrrigationDemo() {
  const { ref, run, reduced, replay } = usePlayOnView<HTMLDivElement>();
  const [hour, setHour] = useState(reduced ? HOURS : 0);

  useEffect(() => {
    if (reduced || run === 0) return;
    let frame = 0;
    const start = performance.now();
    const tick = (now: number) => {
      const t = Math.min(1, (now - start) / DURATION_MS);
      setHour(t * HOURS);
      if (t < 1) frame = requestAnimationFrame(tick);
    };
    frame = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(frame);
  }, [run, reduced]);

  const line = useMemo(() => {
    const whole = Math.floor(hour);
    const coords = SERIES.slice(0, whole + 1).map((value, index) => `${x(index).toFixed(1)},${y(value).toFixed(1)}`);
    if (hour > whole && whole < HOURS) coords.push(`${x(hour).toFixed(1)},${y(moistureAt(hour)).toFixed(1)}`);
    return coords.join(' ');
  }, [hour]);

  const current = moistureAt(Math.min(hour, HOURS - 0.0001));
  const pumping = hour >= VALVE_FROM && hour < VALVE_FROM + VALVE_HOURS;
  const valveShown = hour >= VALVE_FROM;
  const step = caption(Math.min(hour, HOURS - 0.0001));
  const running = !reduced && run > 0 && hour < HOURS;
  const nights = [
    [14, 24],
    [38, 48],
  ] as const;

  return (
    <div ref={ref}>
      <p className="sr-only">
        Example over two days: soil moisture falls during the day and stays flat at night. When it reaches the refill point at {REFILL}%,
        the valve opens for {VALVE_HOURS} hours and moisture rises back towards {FULL}%.
      </p>

      <div aria-hidden="true" className="rounded-3xl bg-ui-warm p-4 sm:p-8">
        <div className="grid gap-4 lg:grid-cols-[minmax(0,1fr)_220px]">
          <div className="rounded-2xl border border-ui-line bg-ui-bg p-3 sm:p-4">
            <svg viewBox={`0 0 ${W} ${H}`} className="h-auto w-full">
              {nights.map(([from, to]) => (
                <rect key={from} x={x(from)} y={PAD.top} width={x(to) - x(from)} height={H - PAD.top - PAD.bottom} fill="var(--color-ui-warm)" />
              ))}
              {/* Comfortable band */}
              <rect x={PAD.left} y={y(FULL)} width={W - PAD.left - PAD.right} height={y(REFILL) - y(FULL)} fill="var(--color-ui-accent-soft)" opacity="0.7" />
              <line x1={PAD.left} x2={W - PAD.right} y1={y(FULL)} y2={y(FULL)} stroke="var(--color-ui-ink-3)" strokeDasharray="4 4" strokeWidth="1" />
              <line x1={PAD.left} x2={W - PAD.right} y1={y(REFILL)} y2={y(REFILL)} stroke="#D97706" strokeDasharray="5 4" strokeWidth="1.5" />
              <text x={W - PAD.right - 4} y={y(FULL) - 6} textAnchor="end" className="ui-chart-label" fill="var(--color-ui-ink-3)">
                Full
              </text>
              <text x={W - PAD.right - 4} y={y(REFILL) + 16} textAnchor="end" className="ui-chart-label" fill="#B45309">
                Refill point
              </text>
              {/* Valve run */}
              <rect
                x={x(VALVE_FROM)}
                y={PAD.top}
                width={x(VALVE_FROM + VALVE_HOURS) - x(VALVE_FROM)}
                height={H - PAD.top - PAD.bottom}
                fill="#38BDF8"
                opacity={valveShown ? 0.18 : 0}
                style={{ transition: 'opacity 400ms ease' }}
              />
              {/* Axis labels */}
              {[0, 12, 24, 36, 48].map((tick) => (
                <text key={tick} x={x(tick)} y={H - 8} textAnchor={tick === 0 ? 'start' : tick === HOURS ? 'end' : 'middle'} className="ui-chart-label" fill="var(--color-ui-ink-3)">
                  {tick === 0 || tick === 24 || tick === 48 ? '06:00' : '18:00'}
                </text>
              ))}
              {[12, 18, 24].map((tick) => (
                <text key={tick} x={PAD.left - 8} y={y(tick) + 4} textAnchor="end" className="ui-chart-label" fill="var(--color-ui-ink-3)">
                  {tick}%
                </text>
              ))}
              {/* Moisture line */}
              <polyline points={line} fill="none" stroke="var(--color-ui-accent)" strokeWidth="3" strokeLinejoin="round" strokeLinecap="round" />
              <circle cx={x(Math.min(hour, HOURS))} cy={y(moistureAt(Math.min(hour, HOURS - 0.0001)))} r="5.5" fill="var(--color-ui-accent)" stroke="#fff" strokeWidth="2" />
            </svg>
          </div>

          <div className="grid grid-cols-3 gap-3 lg:grid-cols-1">
            <div className="rounded-2xl border border-ui-line bg-ui-bg p-3 sm:p-4">
              <p className="text-xs text-ui-ink-3">Soil moisture</p>
              <p className="mt-1 text-xl font-semibold tabular-nums text-ui-ink sm:text-2xl">{current.toFixed(1)}%</p>
            </div>
            <div className="rounded-2xl border border-ui-line bg-ui-bg p-3 sm:p-4">
              <p className="text-xs text-ui-ink-3">Valve</p>
              <p
                className={`mt-1.5 inline-flex items-center gap-1.5 rounded-full px-2.5 py-0.5 text-xs font-medium transition-colors duration-300 sm:text-sm ${
                  pumping ? 'bg-sky-100 text-sky-800' : 'bg-ui-warm text-ui-ink-2'
                }`}
              >
                <span className={`h-1.5 w-1.5 rounded-full ${pumping ? 'animate-pulse bg-sky-500' : 'bg-ui-ink-3'}`} />
                {pumping ? 'Pumping' : 'Closed'}
              </p>
            </div>
            <div className="rounded-2xl border border-ui-line bg-ui-bg p-3 sm:p-4">
              <p className="text-xs text-ui-ink-3">Weather</p>
              <p className="mt-1 text-sm font-medium text-ui-ink">Sunny, 31°C</p>
            </div>
          </div>
        </div>

        <div className="mt-4 min-h-[3.25rem] text-center">
          <p className="text-[15px] font-medium text-ui-ink">{step.title}</p>
          <p className="mt-0.5 text-sm text-ui-ink-2">{step.body}</p>
        </div>
      </div>

      {!reduced && (
        <div className="mt-3 flex justify-end">
          <button
            type="button"
            onClick={replay}
            disabled={running}
            className="inline-flex min-h-10 items-center gap-1.5 rounded-full px-3 text-sm text-ui-ink-2 transition-colors hover:bg-ui-warm hover:text-ui-ink disabled:opacity-40 focus-visible:outline-2 focus-visible:outline-ui-accent"
          >
            <svg viewBox="0 0 24 24" className="h-4 w-4" aria-hidden="true">
              <path d="M4 12a8 8 0 1 0 2.3-5.7M4 4v4h4" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" />
            </svg>
            Replay
          </button>
        </div>
      )}
    </div>
  );
}
