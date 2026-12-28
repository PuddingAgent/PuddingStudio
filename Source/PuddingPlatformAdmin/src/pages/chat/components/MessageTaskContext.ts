import { createContext } from 'react';

// Embedded transcripts do not own Studio navigation. A host may opt in to draft creation.
export const MessageTaskContext = createContext<((text: string) => void) | undefined>(undefined);
