import { ref } from 'vue'

// Module-level (not a composable factory) so every component that imports this
// shares the same reactive flag — App.vue owns the settings UI, AppliancePalette
// consumes it for the inventory view.
const LS_KEY = 'trackOwnedItems'

const trackOwnedItems = ref(false)
try { trackOwnedItems.value = localStorage.getItem(LS_KEY) === 'true' } catch (e) { /* ignore */ }

function setTrackOwnedItems(value) {
  trackOwnedItems.value = !!value
  try { localStorage.setItem(LS_KEY, trackOwnedItems.value ? 'true' : 'false') } catch (e) { /* ignore */ }
}

function toggleTrackOwnedItems() {
  setTrackOwnedItems(!trackOwnedItems.value)
}

export { trackOwnedItems, setTrackOwnedItems, toggleTrackOwnedItems }
