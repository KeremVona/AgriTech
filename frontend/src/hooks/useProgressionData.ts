import { useState, useEffect } from 'react';
import type { SupportedCropId } from '../models/agronomicTimelineModel.ts';
import type { CropProgressionData, ProgressionManifest, ProgressionStage } from '../types/progression.ts';
import {
  getProgressionManifest,
  getCropProgression,
  resolveProgressionStage,
} from '../services/progressionService.ts';

export interface UseProgressionDataResult {
  manifest: ProgressionManifest | null;
  cropData: CropProgressionData | null;
  activeStage: ProgressionStage | null;
  loading: boolean;
  error: Error | null;
}

/**
 * Hook to consume 8-crop disease progression assets and active stage.
 */
export function useProgressionData(
  selectedCrop: SupportedCropId,
  sliderPercentage: number
): UseProgressionDataResult {
  const [manifest, setManifest] = useState<ProgressionManifest | null>(null);
  const [cropData, setCropData] = useState<CropProgressionData | null>(null);
  const [loading, setLoading] = useState<boolean>(true);
  const [error, setError] = useState<Error | null>(null);
  const [prevCrop, setPrevCrop] = useState<SupportedCropId>(selectedCrop);

  // React 19 pattern: sync loading state during render when input prop changes
  if (prevCrop !== selectedCrop) {
    setPrevCrop(selectedCrop);
    setLoading(true);
  }

  useEffect(() => {
    let isMounted = true;

    Promise.all([
      getProgressionManifest(),
      getCropProgression(selectedCrop),
    ])
      .then(([loadedManifest, loadedCrop]) => {
        if (isMounted) {
          setManifest(loadedManifest);
          setCropData(loadedCrop);
          setLoading(false);
        }
      })
      .catch((err) => {
        if (isMounted) {
          setError(err instanceof Error ? err : new Error(String(err)));
          setLoading(false);
        }
      });

    return () => {
      isMounted = false;
    };
  }, [selectedCrop]);

  const activeStage = cropData
    ? resolveProgressionStage(cropData.stages, sliderPercentage)
    : null;

  return {
    manifest,
    cropData,
    activeStage,
    loading,
    error,
  };
}
