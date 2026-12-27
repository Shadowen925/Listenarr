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
import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { createPinia } from 'pinia'
import IndexerFormModal from '@/components/settings/IndexerFormModal.vue'

describe('IndexerFormModal', () => {
  it('offers direct access only for the AudioBook Bay feed and preserves unrelated settings', async () => {
    const wrapper = mount(IndexerFormModal, {
      global: { plugins: [createPinia()] },
      props: { visible: true, editingIndexer: null },
    })
    const feed = {
      id: 3,
      name: 'AudioBook Bay',
      implementation: 'Torznab',
      url: 'http://jackett/api/v2.0/indexers/audiobookbay/results/torznab/',
      additionalSettings: '{"other":1}',
    }
    await wrapper.setProps({ editingIndexer: feed as never })
    const vm = wrapper.vm as unknown as {
      directFirst: boolean
      buildIndexerPayload: () => { additionalSettings: string }
    }
    expect(vm.directFirst).toBe(false)
    vm.directFirst = true
    expect(JSON.parse(vm.buildIndexerPayload().additionalSettings)).toEqual({
      other: 1,
      audioBookBayDirectFirst: true,
    })
    await wrapper.setProps({
      editingIndexer: { ...feed, additionalSettings: '{"audioBookBayDirectFirst":true}' } as never,
    })
    expect(vm.directFirst).toBe(true)
    vm.directFirst = false
    expect(JSON.parse(vm.buildIndexerPayload().additionalSettings).audioBookBayDirectFirst).toBe(
      false,
    )
    await wrapper.setProps({
      editingIndexer: {
        ...feed,
        url: 'http://jackett/api/v2.0/indexers/other/results/torznab/',
      } as never,
    })
    expect(vm.directFirst).toBe(false)
    expect(wrapper.text()).not.toContain('Search AudioBook Bay directly first')
  })

  it('renders API key input as PasswordInput for Newznab/Torznab', async () => {
    const wrapper = mount(IndexerFormModal, {
      global: { plugins: [createPinia()] },
      props: { visible: true, editingIndexer: null },
    })

    await wrapper.setProps({
      editingIndexer: {
        id: 1,
        name: 'Test Indexer',
        implementation: 'Newznab',
        url: 'https://example.test',
        apiKey: 'secret',
      } as unknown,
    })
    await wrapper.vm.$nextTick()

    // PasswordInput is a child component; assert it exists and its `modelValue` is populated
    const pwdComp = wrapper.findComponent({ name: 'PasswordInput' })
    expect(pwdComp.exists()).toBe(true)
    expect(pwdComp.props('modelValue')).toBe('secret')
  })
})
