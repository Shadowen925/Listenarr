/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'

// We'll mock getIndexers so we can control its resolution during the test
describe('IndexersTab', () => {
  beforeEach(() => {
    vi.resetModules()
    // Mock signalR before any module imports to prevent the auto-connect at module
    // load time (signalr.ts calls signalRService.connect() immediately), which
    // attempts a real WebSocket connection and schedules retries that hang the test.
    vi.doMock('@/services/signalr', () => ({
      signalRService: { onIndexersUpdated: vi.fn(() => () => {}) },
    }))
  })

  it('distinguishes a valid empty result from a paused indexer', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    vi.doMock('@/services/api', async (importOriginal) => ({
      ...(await importOriginal<typeof import('@/services/api')>()),
      getIndexers: vi.fn().mockResolvedValue(
        [1, 2].map((id) => ({
          id,
          name: `Indexer ${id}`,
          type: 'Torrent',
          implementation: 'Torznab',
          isEnabled: true,
        })),
      ),
      getIndexerHealth: vi.fn().mockResolvedValue([
        { indexerId: 1, consecutiveFailures: 0, lastResultCount: 0, lastDurationMs: 150 },
        {
          indexerId: 2,
          consecutiveFailures: 2,
          lastFailure: 'IndexerTimeout',
          lastDurationMs: 55000,
          lastFailureAt: '2026-01-01T00:00:00Z',
          retryAt: '2099-01-01T00:00:00Z',
        },
      ]),
    }))
    const component = (await import('@/views/settings/IndexersTab.vue')).default
    const wrapper = mount(component, { global: { plugins: [pinia] } })
    await new Promise((resolve) => setTimeout(resolve, 0))
    expect(wrapper.text()).toContain('Healthy, 0 results in 150 ms')
    expect(wrapper.text()).toContain('Paused until')
    expect(wrapper.text()).toContain('Request timed out')
    wrapper.unmount()
  })

  it('shows loading state while fetching indexers', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)

    let resolveFn: (value: unknown) => void = () => {}

    // Use doMock so the module is mocked for subsequent imports in this test
    vi.doMock('@/services/api', async (importOriginal) => {
      const actual = await importOriginal()
      return {
        ...(actual as unknown),
        getIndexers: vi.fn(() => new Promise((res) => (resolveFn = res))),
        getProwlarrImportSettings: vi.fn().mockResolvedValue({
          url: '',
          port: undefined,
          tagFilter: '',
          hasSavedApiKey: false,
        }),
      }
    })

    const IndexersTab = (await import('@/views/settings/IndexersTab.vue')).default

    const wrapper = mount(IndexersTab, { global: { plugins: [pinia] } })

    // Allow Vue to flush lifecycle effects
    await wrapper.vm.$nextTick()

    // While the promise is pending the loading indicator should be visible
    expect(wrapper.find('.loading-state').exists()).toBe(true)

    // Resolve the pending API call and wait for the DOM to update
    resolveFn([])
    await new Promise((r) => setTimeout(r, 0))
    await wrapper.vm.$nextTick()

    // After resolution, the empty-state should be shown (no indexers)
    expect(wrapper.find('.empty-state').exists()).toBe(true)
  })

  it('loads saved Prowlarr connection fields from the API', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)

    vi.doMock('@/services/api', async (importOriginal) => {
      const actual = await importOriginal()
      return {
        ...(actual as unknown),
        getIndexers: vi.fn().mockResolvedValue([]),
        getProwlarrImportSettings: vi.fn().mockResolvedValue({
          url: 'http://localhost',
          port: 9696,
          tagFilter: 'audiobooks',
          hasSavedApiKey: true,
        }),
      }
    })

    const IndexersTab = (await import('@/views/settings/IndexersTab.vue')).default

    const wrapper = mount(IndexersTab, {
      attachTo: document.body,
      global: { plugins: [pinia] },
    })

    ;(wrapper.vm as unknown as { openProwlarrImport: () => void }).openProwlarrImport()
    await wrapper.vm.$nextTick()

    await new Promise((resolve) => setTimeout(resolve, 0))
    await wrapper.vm.$nextTick()

    expect((wrapper.get('#prowlarr-url').element as HTMLInputElement).value).toBe(
      'http://localhost',
    )
    expect((wrapper.get('#prowlarr-port').element as HTMLInputElement).value).toBe('9696')
    expect((wrapper.get('#prowlarr-tag-filter').element as HTMLInputElement).value).toBe(
      'audiobooks',
    )
    expect((wrapper.get('#prowlarr-key').element as HTMLInputElement).value).toBe('')
    expect(wrapper.text()).toContain('saved API key is already stored securely on the server')

    wrapper.unmount()
  })

  it('sends clearPort when the saved Prowlarr port is cleared before import', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)

    const importProwlarrIndexers = vi.fn().mockResolvedValue({
      addedCount: 0,
      skippedCount: 0,
    })

    vi.doMock('@/services/api', async (importOriginal) => {
      const actual = await importOriginal()
      return {
        ...(actual as unknown),
        getIndexers: vi.fn().mockResolvedValue([]),
        getProwlarrImportSettings: vi.fn().mockResolvedValue({
          url: 'http://localhost',
          port: 9696,
          tagFilter: '',
          hasSavedApiKey: true,
        }),
        importProwlarrIndexers,
      }
    })

    const IndexersTab = (await import('@/views/settings/IndexersTab.vue')).default

    const wrapper = mount(IndexersTab, {
      attachTo: document.body,
      global: { plugins: [pinia] },
    })

    ;(wrapper.vm as unknown as { openProwlarrImport: () => void }).openProwlarrImport()
    await wrapper.vm.$nextTick()
    await new Promise((resolve) => setTimeout(resolve, 0))
    await wrapper.vm.$nextTick()

    await wrapper.get('#prowlarr-port').setValue('')

    await (
      wrapper.vm as unknown as { importFromProwlarr: () => Promise<void> }
    ).importFromProwlarr()

    expect(importProwlarrIndexers).toHaveBeenCalledWith({
      url: 'http://localhost',
      clearPort: true,
      tagFilter: '',
    })

    wrapper.unmount()
  })

  it('handles numeric prowlarrPort state when importing', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)

    const importProwlarrIndexers = vi.fn().mockResolvedValue({
      addedCount: 0,
      skippedCount: 0,
    })

    vi.doMock('@/services/api', async (importOriginal) => {
      const actual = await importOriginal()
      return {
        ...(actual as unknown),
        getIndexers: vi.fn().mockResolvedValue([]),
        getProwlarrImportSettings: vi.fn().mockResolvedValue({
          url: 'http://localhost',
          port: 9696,
          tagFilter: '',
          hasSavedApiKey: true,
        }),
        importProwlarrIndexers,
      }
    })

    const IndexersTab = (await import('@/views/settings/IndexersTab.vue')).default

    const wrapper = mount(IndexersTab, {
      attachTo: document.body,
      global: { plugins: [pinia] },
    })

    ;(wrapper.vm as unknown as { openProwlarrImport: () => void }).openProwlarrImport()
    await wrapper.vm.$nextTick()
    await new Promise((resolve) => setTimeout(resolve, 0))
    await wrapper.vm.$nextTick()
    ;(wrapper.vm as unknown as { prowlarrPort: number }).prowlarrPort = 9696

    await (
      wrapper.vm as unknown as { importFromProwlarr: () => Promise<void> }
    ).importFromProwlarr()

    expect(importProwlarrIndexers).toHaveBeenCalledWith({
      url: 'http://localhost',
      port: 9696,
      clearPort: false,
      tagFilter: '',
    })

    wrapper.unmount()
  })
})
