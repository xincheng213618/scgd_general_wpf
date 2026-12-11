import assert from 'node:assert/strict'
import test from 'node:test'
import { readReleaseHeading, selectReleaseSections } from '../src/utils/deviceUpdateReleaseNotes.ts'

const sections = ['1.4.18.111', '1.4.18.110', '1.4.18.109', '1.4.18.108', '1.4.18.99']
  .map((version) => ({ version, html: `<p>${version}</p>` }))

test('uses explicit numeric version headings from the published notes', () => {
  assert.equal(readReleaseHeading('[1.4.18.110] 2026.12.11'), '1.4.18.110')
  assert.equal(readReleaseHeading('v1.4.18.109 (2026-12-11)'), '1.4.18.109')
  assert.equal(readReleaseHeading('升级到 1.4.18.110'), null)
  assert.equal(readReleaseHeading('[1.4.18.110-preview]'), null)
})

test('selects all documented releases after the old version through the downloaded version', () => {
  const result = selectReleaseSections(sections, '1.4.18.108', '1.4.18.110')
  assert.deepEqual(result.sections.map(({ version }) => version), ['1.4.18.110', '1.4.18.109'])
  assert.equal(result.hasTarget, true)
})

test('unknown or newer previous versions show only exact target notes', () => {
  for (const fromVersion of [null, 'unknown', '1.4.18.111']) {
    const result = selectReleaseSections(sections, fromVersion, '1.4.18.110')
    assert.deepEqual(result.sections.map(({ version }) => version), ['1.4.18.110'])
  }
})

test('keeps documented intermediate versions when the target has no published notes', () => {
  const result = selectReleaseSections(sections, '1.4.18.109', '1.4.18.112')
  assert.deepEqual(result.sections.map(({ version }) => version), ['1.4.18.111', '1.4.18.110'])
  assert.equal(result.hasTarget, false)
})

test('includes the three published Spectrum versions inside the installed version range', () => {
  const spectrumSections = ['2.3.3.39', '2.3.3.38', '2.3.3.37', '2.3.3.36', '2.3.3.35']
    .map((version) => ({ version, html: `<p>Spectrum ${version}</p>` }))
  const result = selectReleaseSections(spectrumSections, '2.3.3.35', '2.3.3.38')
  assert.deepEqual(result.sections.map(({ version }) => version), ['2.3.3.38', '2.3.3.37', '2.3.3.36'])
  assert.equal(result.hasTarget, true)
})
