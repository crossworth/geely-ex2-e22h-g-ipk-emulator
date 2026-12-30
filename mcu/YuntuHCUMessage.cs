using System;
using System.Security.Cryptography;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuHCUMessage : IDisposable
    {
        public enum Algorithm
        {
            Ecb, Cbc, Ctr, Ccm, Cmac, Sha256, Sha384, Sm4,
        }

        public YuntuHCUMessage(Algorithm mode, byte[] key, byte[] state)
        {
            Mode = mode;
            State = state;
            if(mode == Algorithm.Sha256 || mode == Algorithm.Sha384)
            {
                hash = IncrementalHash.CreateHash(mode == Algorithm.Sha256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384);
                return;
            }
            if(mode == Algorithm.Sm4)
            {
                sm4 = new YuntuSM4(key);
                return;
            }
            aes = Aes.Create();
            aes.Key = key;
            if(mode == Algorithm.Ccm)
            {
                tagMask = Encrypt(state);
                counterWidth = (state[0] & 7) + 1;
                ccmMac = new byte[16];
            }
        }

        public Algorithm Mode { get; }
        public byte[] State { get; }
        public bool IsDigest => hash != null;
        public bool RetainsMessageContext => UsesMessageContext(Mode);
        public bool WritesBlockOutput => !IsDigest && Mode != Algorithm.Cmac;

        public static bool UsesMessageContext(Algorithm mode) =>
            mode == Algorithm.Ccm || mode == Algorithm.Cmac || mode == Algorithm.Sha256 || mode == Algorithm.Sha384;

        public byte[] Process(byte[] block, int validBytes, bool encrypt, bool authenticateOnly)
        {
            switch(Mode)
            {
                case Algorithm.Sm4:
                    return sm4.Transform(block, encrypt);
                case Algorithm.Ccm:
                    return ProcessCcm(block, validBytes, encrypt, authenticateOnly);
                case Algorithm.Cmac:
                    AppendCmac(block, validBytes);
                    return null;
                case Algorithm.Sha256:
                case Algorithm.Sha384:
                    hash.AppendData(block, 0, validBytes);
                    return null;
                case Algorithm.Ecb:
                    return encrypt ? Encrypt(block) : aes.DecryptEcb(block, PaddingMode.None);
                case Algorithm.Cbc:
                    if(encrypt)
                    {
                        Xor(block, State);
                        var ciphertext = Encrypt(block);
                        ciphertext.CopyTo(State, 0);
                        return ciphertext;
                    }
                    var plaintext = aes.DecryptEcb(block, PaddingMode.None);
                    Xor(plaintext, State);
                    block.CopyTo(State, 0);
                    return plaintext;
                case Algorithm.Ctr:
                    Xor(block, Encrypt(State));
                    IncrementCounter(State.Length);
                    return block;
                default:
                    throw new ArgumentOutOfRangeException(nameof(Mode));
            }
        }

        public byte[] Finish()
        {
            if(hash != null)
            {
                return hash.GetHashAndReset();
            }
            if(Mode == Algorithm.Ccm)
            {
                Xor(ccmMac, tagMask);
                return ccmMac;
            }
            var subkey = Encrypt(new byte[16]);
            Double(subkey);
            if(tailBytes != tail.Length)
            {
                tail[tailBytes] = 0x80;
                Array.Clear(tail, tailBytes + 1, tail.Length - tailBytes - 1);
                Double(subkey);
            }
            Xor(tail, subkey);
            Xor(tail, State);
            return Encrypt(tail);
        }

        public void Dispose()
        {
            aes?.Dispose();
            hash?.Dispose();
        }

        private void AppendCmac(byte[] block, int length)
        {
            var offset = 0;
            while(offset < length)
            {
                if(tailBytes == tail.Length)
                {
                    Xor(tail, State);
                    Encrypt(tail).CopyTo(State, 0);
                    tailBytes = 0;
                }
                var copy = Math.Min(length - offset, tail.Length - tailBytes);
                Array.Copy(block, offset, tail, tailBytes, copy);
                offset += copy;
                tailBytes += copy;
            }
        }

        private byte[] ProcessCcm(byte[] block, int length, bool encrypt, bool authenticateOnly)
        {
            if(authenticateOnly)
            {
                AuthenticateCcmBlock(block, length);
                return null;
            }
            if(encrypt)
            {
                AuthenticateCcmBlock(block, length);
            }
            IncrementCounter(counterWidth);
            Xor(block, Encrypt(State));
            if(!encrypt)
            {
                AuthenticateCcmBlock(block, length);
            }
            return block;
        }

        private void AuthenticateCcmBlock(byte[] block, int length)
        {
            for(var i = 0; i < length; i++)
            {
                ccmMac[i] ^= block[i];
            }
            Encrypt(ccmMac).CopyTo(ccmMac, 0);
        }

        private void IncrementCounter(int bytes)
        {
            for(var index = State.Length - 1; index >= State.Length - bytes; index--)
            {
                if(++State[index] != 0)
                {
                    break;
                }
            }
        }

        private byte[] Encrypt(byte[] block) => aes.EncryptEcb(block, PaddingMode.None);

        private static void Double(byte[] block)
        {
            var carry = 0;
            for(var index = block.Length - 1; index >= 0; index--)
            {
                var nextCarry = block[index] >> 7;
                block[index] = (byte)((block[index] << 1) | carry);
                carry = nextCarry;
            }
            if(carry != 0)
            {
                block[block.Length - 1] ^= 0x87;
            }
        }

        private static void Xor(byte[] target, byte[] operand)
        {
            for(var i = 0; i < target.Length; i++)
            {
                target[i] ^= operand[i];
            }
        }

        private readonly Aes aes;
        private readonly IncrementalHash hash;
        private readonly YuntuSM4 sm4;
        private readonly byte[] ccmMac, tagMask;
        private readonly int counterWidth;
        private readonly byte[] tail = new byte[16];
        private int tailBytes;
    }
}
