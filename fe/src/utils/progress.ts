// A rounded 100% can make a stalled transfer look ready to import.
export function displayPercent(value: number): number {
  return value >= 100 ? 100 : Math.min(99, Math.max(0, Math.round(value)))
}
