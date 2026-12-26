export function recoveryAction(state: unknown): string | undefined {
  if (state === 'RecheckRequired') return 'Recheck required'
  if (state === 'IdentityUnverified') return 'Check book link'
  return undefined
}
