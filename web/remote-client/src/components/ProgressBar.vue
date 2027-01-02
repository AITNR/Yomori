<script setup lang="ts">
defineProps<{ value: number; max: number }>()
</script>

<template>
  <div class="progress" role="progressbar" :aria-valuenow="value" :aria-valuemax="max" aria-label="已完成项目数">
    <span :style="{ width: (max ? Math.min(100, value / max * 100) : 0) + '%' }"></span>
  </div>
</template>
