<script setup lang="ts">
const props = withDefaults(defineProps<{ name: string; size?: number }>(), { size: 18 })

const paths: Record<string, string> = {
  home: 'M3 10.5 12 3l9 7.5v9a1 1 0 0 1-1 1h-5v-6h-6v6H4a1 1 0 0 1-1-1z',
  calendar: 'M5 3v3m14-3v3M4 8h16M5 5h14a1 1 0 0 1 1 1v14H4V6a1 1 0 0 1 1-1Zm3 7h3m2 0h3m-8 4h3m2 0h3',
  logs: 'M5 4h14v16H5zM8 8h8M8 12h8M8 16h5',
  device: 'M4 5h16v11H4zM8 20h8M12 16v4',
  refresh: 'M20 11a8 8 0 1 0 1 4m-1-4v-4m0 4h-4',
  arrow: 'M5 12h13m-5-5 5 5-5 5',
  back: 'M19 12H5m6-6-6 6 6 6',
  play: 'm8 5 10 7-10 7z',
  stop: 'M6 6h12v12H6z',
  check: 'm5 12 4 4L19 6',
  alert: 'm12 4 9 16H3zM12 9v5m0 3v.5',
  clock: 'M12 7v5l3 2m6-2a9 9 0 1 1-18 0 9 9 0 0 1 18 0Z',
  wifi: 'M3 9a14 14 0 0 1 18 0M6 13a9 9 0 0 1 12 0m-9 4a4 4 0 0 1 6 0M12 20h.01',
  offline: 'm4 4 16 16M7 7a10 10 0 0 0-4 5m7-3a6 6 0 0 0-2 2m8-5a10 10 0 0 1 4 6m-7-3a6 6 0 0 1 2 2M12 20h.01',
  shield: 'M12 3 20 6v5c0 5-3.5 8.5-8 10-4.5-1.5-8-5-8-10V6z',
  lock: 'M6 10h12v10H6zM8 10V7a4 4 0 0 1 8 0v3',
  close: 'm6 6 12 12M18 6 6 18',
  chevron: 'm9 6 6 6-6 6',
  search: 'm20 20-4.5-4.5m2-5.5a7.5 7.5 0 1 1-15 0 7.5 7.5 0 0 1 15 0Z',
}
</script>

<template>
  <svg class="icon" :width="props.size" :height="props.size" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
    <path :d="paths[props.name] ?? paths.alert" />
  </svg>
</template>
