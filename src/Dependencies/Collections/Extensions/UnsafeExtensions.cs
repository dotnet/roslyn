// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace System.Runtime.CompilerServices;

internal static class UnsafeExtensions
{
#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TTo BitCast<TFrom, TTo>(TFrom source)
        where TFrom : unmanaged
        where TTo : unmanaged
        => Unsafe.BitCast<TFrom, TTo>(source);
#else
    extension(Unsafe)
    {
        // Adapted from https://github.com/dotnet/runtime/blob/5535e31a712343a63f5d7d796cd874e563e5ac14/src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/Unsafe.cs#L248-L257
        // Unmanaged constraints keep GC references out of this managed fallback.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TTo BitCast<TFrom, TTo>(TFrom source)
            where TFrom : unmanaged
            where TTo : unmanaged
        {
            if (Unsafe.SizeOf<TFrom>() != Unsafe.SizeOf<TTo>())
            {
                throw new System.NotSupportedException();
            }

            // SAFETY: Both types contain no GC references and have equal sizes; the unaligned read copies only the live source local.
            return unsafe (Unsafe.ReadUnaligned<TTo>(ref Unsafe.As<TFrom, byte>(ref source)));
        }
    }
#endif
}
