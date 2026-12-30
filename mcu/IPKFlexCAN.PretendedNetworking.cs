using System;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.CAN
{
    public partial class IPKFlexCAN
    {
        protected virtual bool SupportsNetworkingInStop => false;
        protected virtual (ulong Frequency, ulong Divider) NetworkingClock => ProtocolEngineClock;
        protected bool NetworkingCanReceive => networkingActive && NetworkingClock.Frequency != 0;
        protected uint NetworkingSession { get; private set; }

        protected void InvalidateNetworkingReception() => NetworkingSession++;

        protected void ReceiveNetworkingFrame(CANMessageFrame frame)
        {
            if(!NetworkingCanReceive || frame.FDFormat || frame.Data.Length > 8 || !MatchesNetworkingFilter(frame))
            {
                return;
            }

            if(networkingMatchCount >= networkingBuffers.Length)
            {
                Array.Copy(networkingBuffers, 1, networkingBuffers, 0, networkingBuffers.Length - 1);
            }
            var control = (GetFrameDLC(frame) << 16) | (frame.ExtendedFormat ? 3u << 21 : 0) | (frame.RemoteFrame ? 1u << 20 : 0);
            networkingBuffers[Math.Min(networkingMatchCount, networkingBuffers.Length - 1)] =
                (control, frame.ExtendedId, NetworkingPayloadWord(frame, 0), NetworkingPayloadWord(frame, 4));
            networkingMatchCount = Math.Min(networkingMatchCount + 1, byte.MaxValue);
            var requiredMatches = (networkingControl & NetworkingCountEnable) != 0 ? (networkingControl >> 8) & 0xff : 1;
            if(requiredMatches != 0 && networkingMatchCount >= requiredMatches)
            {
                SignalNetworkingWake(NetworkingMatchFlag);
            }
        }

        private void DefinePretendedNetworking()
        {
            if(networkingTimer == null)
            {
                return;
            }

            Registers.NetworkingControl1.Define(this, softResettable: false)
                .WithValueField(0, 18, valueProviderCallback: _ => networkingControl, writeCallback: (_, value) =>
                {
                    networkingControl = ((uint)value & NetworkingWakeFlags)
                        | (Freeze ? (uint)value & NetworkingFilterControlMask : networkingControl & NetworkingFilterControlMask);
                    UpdateNetworkingWake();
                });
            Registers.NetworkingControl2.Define(this, softResettable: false)
                .WithValueField(0, 16, valueProviderCallback: _ => networkingTimeout, writeCallback: (_, value) =>
                {
                    if(Freeze)
                    {
                        networkingTimeout = (uint)value;
                    }
                });
            Registers.NetworkingWakeMatch.Define(this, softResettable: false)
                .WithValueField(8, 8, FieldMode.Read, valueProviderCallback: _ => (uint)networkingMatchCount)
                .WithValueField(16, 2, valueProviderCallback: _ => networkingStatus >> 16, writeCallback: (_, value) =>
                {
                    networkingStatus &= ~((uint)value << 16);
                    UpdateWakeUpIRQ();
                });
            Registers.NetworkingFilters.Define32Many(this, (uint)networkingFilter.Length, (register, index) =>
                register.WithValueField(0, 32, valueProviderCallback: _ => networkingFilter[index], writeCallback: (_, value) =>
                {
                    if(Freeze)
                    {
                        networkingFilter[index] = (uint)value & NetworkingFilterMasks[index];
                    }
                }), softResettable: false);
            Registers.NetworkingWakeBuffers.Define32Many(this, (uint)networkingBuffers.Length * 4, (register, index) =>
                register.WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => ReadNetworkingBuffer(index)), softResettable: false);
        }

        private bool MatchesNetworkingFilter(CANMessageFrame frame)
        {
            var type = (frame.ExtendedFormat ? 1u << 30 : 0) | (frame.RemoteFrame ? 1u << 29 : 0);
            var idMask = frame.ExtendedFormat ? 0x1fffffffu : 0x1ffc0000u;
            const uint frameTypeMask = 3u << 29; // IDE and RTR.
            var id1 = networkingFilter[0];
            var id2 = networkingFilter[4];
            if(((type ^ id1) & id2 & frameTypeMask) != 0
                || !MatchesNetworkingValue((networkingControl >> 2) & 3, frame.ExtendedId, id1 & idMask, id2 & idMask))
            {
                return false;
            }
            if((networkingControl & NetworkingPayloadEnable) == 0)
            {
                return true;
            }

            var dlc = GetFrameDLC(frame);
            var dlcFilter = networkingFilter[1];
            if(frame.RemoteFrame || dlc < (dlcFilter >> 16) || dlc > (dlcFilter & 0xf))
            {
                return false;
            }
            var payload = ((ulong)NetworkingPayloadWord(frame, 4) << 32) | NetworkingPayloadWord(frame, 0);
            var lower = ((ulong)networkingFilter[3] << 32) | networkingFilter[2];
            var upperOrMask = ((ulong)networkingFilter[6] << 32) | networkingFilter[5];
            return MatchesNetworkingValue((networkingControl >> 4) & 3, payload, lower, upperOrMask);
        }

        private static bool MatchesNetworkingValue(uint mode, ulong value, ulong first, ulong second)
            => mode switch
            {
                0 => ((value ^ first) & second) == 0,
                1 => value >= first,
                2 => value <= first,
                _ => value >= first && value <= second,
            };

        private uint ReadNetworkingBuffer(int index)
        {
            var buffer = networkingBuffers[index / 4];
            return (index % 4) switch
            {
                0 => buffer.Control,
                1 => buffer.Identifier,
                2 => buffer.Data0To3,
                _ => buffer.Data4To7,
            };
        }

        private static uint NetworkingPayloadWord(CANMessageFrame frame, int offset)
        {
            uint value = 0;
            if(!frame.RemoteFrame)
            {
                for(var index = offset; index < Math.Min(offset + 4, frame.Data.Length); index++)
                {
                    value |= (uint)frame.Data[index] << (24 - (index - offset) * 8);
                }
            }
            return value;
        }

        private void UpdatePretendedNetworking()
        {
            if(networkingTimer == null)
            {
                return;
            }
            var clock = NetworkingClock;
            var active = networkingEnabled.Value && (Doze || (Stop && moduleState == State.Normal && SupportsNetworkingInStop));
            if(networkingActive != active)
            {
                networkingActive = active;
                NetworkingSession++;
                networkingTimeoutPending = active && networkingTimeout != 0;
                if(active)
                {
                    networkingMatchCount = 0;
                    if(networkingTimeoutPending)
                    {
                        networkingTimer.RestartPhase();
                        networkingTimer.SetNextInterval(networkingTimeout * 64 * NominalBitCycles * clock.Divider);
                        networkingTimerDivider = clock.Divider;
                    }
                }
            }
            if(clock != networkingInputClock)
            {
                networkingInputClock = clock;
                NetworkingSession++;
            }
            if(networkingTimeoutPending && clock.Frequency != 0)
            {
                networkingTimer.RetimeCountdown(clock.Frequency, networkingTimerDivider, clock.Divider);
                networkingTimerDivider = clock.Divider;
            }
            networkingTimer.Enabled = networkingTimeoutPending && clock.Frequency != 0;
        }

        private void OnNetworkingTimeout()
        {
            networkingTimeoutPending = false;
            SignalNetworkingWake(NetworkingTimeoutFlag);
        }

        private void SignalNetworkingWake(uint flag)
        {
            networkingStatus |= flag;
            UpdateNetworkingWake();
        }

        private void UpdateNetworkingWake()
        {
            if(Doze && !Stop && (networkingStatus & networkingControl & NetworkingWakeFlags) != 0)
            {
                SetState(State.Normal);
            }
            UpdateWakeUpIRQ();
        }

        private void ResetPretendedNetworking(bool software)
        {
            networkingTimer?.Reset();
            NetworkingSession++;
            networkingInputClock = default;
            networkingTimerDivider = 1;
            networkingActive = networkingTimeoutPending = false;
            if(!software)
            {
                networkingControl = networkingTimeout = networkingStatus = 0;
                networkingMatchCount = 0;
                Array.Clear(networkingFilter, 0, networkingFilter.Length);
                Array.Clear(networkingBuffers, 0, networkingBuffers.Length);
            }
        }

        private const uint NetworkingEnable = 1u << 14, NetworkingMatchFlag = 1u << 16, NetworkingTimeoutFlag = 1u << 17;
        private const uint NetworkingWakeFlags = NetworkingMatchFlag | NetworkingTimeoutFlag;
        private const uint NetworkingCountEnable = 2, NetworkingPayloadEnable = 1, NetworkingFilterControlMask = 0xff3f;
        private static readonly uint[] NetworkingFilterMasks = { 0x7fffffffu, 0x000f000fu, uint.MaxValue, uint.MaxValue,
            0x7fffffffu, uint.MaxValue, uint.MaxValue };
        private readonly uint[] networkingFilter = new uint[7];
        private readonly (uint Control, uint Identifier, uint Data0To3, uint Data4To7)[] networkingBuffers =
            new (uint, uint, uint, uint)[4];
        private readonly YuntuCycleTimer networkingTimer;
        private IFlagRegisterField networkingEnabled;
        private uint networkingControl, networkingTimeout, networkingStatus;
        private (ulong Frequency, ulong Divider) networkingInputClock;
        private ulong networkingTimerDivider = 1;
        private int networkingMatchCount;
        private bool networkingActive, networkingTimeoutPending;
    }
}
