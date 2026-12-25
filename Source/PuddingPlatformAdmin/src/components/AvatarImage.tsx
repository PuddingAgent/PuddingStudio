import { Avatar, type AvatarProps } from 'antd';
import React from 'react';
import { useAvatarImage } from '@/hooks/usePrivateImage';

export { useAvatarImage };

export function AvatarImage({
  src,
  ...props
}: Omit<AvatarProps, 'src'> & { src?: string | null }) {
  const image = useAvatarImage(src);
  return <Avatar {...props} src={image} />;
}
