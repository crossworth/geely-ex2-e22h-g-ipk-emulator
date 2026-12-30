#!/bin/sh
set -eu

usage() {
    printf 'Usage: %s {acmp|adc-model|board-inputs|can|cpu|crc|debug|dma|dwt|efm|efm-nvr|emu|etmr|ewdg|gpio|hcu|i2c|intm|linflexd|mmio|nvic|pcu|ptu|rcu|rtc|scu|spi-model|timers|tmu|trng|wdg|wku} [path-to-renode]\n' "$0" >&2
    printf '       %s {adc|backlight|boot|efm-banks|efm-driver|efm-recovery|ivi-off|lighting|probe|reset|spi|ucom|wake} path-to-renode pflash.bin dflash.bin\n' "$0" >&2
    exit 2
}

check_image() {
    if [ ! -f "$1" ] || [ ! -r "$1" ] || [ "$(wc -c < "$1")" -ne "$2" ]; then
        printf 'Expected a readable %s image of %s bytes: %s\n' "$3" "$2" "$1" >&2
        exit 2
    fi
}

[ "$#" -ge 1 ] || usage
suite=$1
sources=
checks=
firmware_checks=
case "$suite" in
    acmp)
        sources=YuntuACMPTests.cs
        checks='ACMPGuestInterruptTiming CIMControlTiming ACMPDACReferences ACMPPadRouting ACMPEdgeSelection ACMPFilterSampling
                ACMPContinuousPhase ACMPContinuousPolarity ACMPFilterClockGate ACMPExactIPCClock
                ACMPTriggerAndWindowRoutes ACMPFractionalPLLFunctionalClock ACMPFunctionalTriggerClock ACMPGuestTriggerClock
                ACMPStandbyTrigger ACMPBusClock ACMPSharedPadSelection ACMPDedicatedPadSelection
                ACMPOneShotAutoDisable ACMPActivePads ACMPDMARequest ACMPIPCReset
                ACMPPowerDownWake ACMPCommonPowerDownWake' ;;
    adc-model)
        sources=YuntuADCTests.cs
        checks='ADCRegisterAccess ADCPanelInputs ADCPadSampling ADCInternalReferences ADCResolutionAndFIFOFormat
                ADCTemperatureSensorAndDisable ADCIPCReset ADCConversionModesAndAutoOff ADCWatchdogAndFIFO
                ADCFractionalClockPhase ADCFractionalPLLFunctionalClock ADCFractionalPLLTriggerHandoff
                ADCExactPrescaler ADCCombinedPrescalers ADCExactFlagClearClock ADCStatusClearAndCIMPulse
                ADCFIFOSharedWithDMA ADCContinuousDMASequences ADCDualDMABuffers ADCFIFOFromCPU
                ADCGuestReadyTiming ADCGuestStartDeadline ADCGuestTimingStoreMultiple ADCGuestGateFault ADCShutdownFromCPU ADCAutoOffFromCPU
                ADCWaitFromCPU ADCGuestFIFOResume ADCFlagClearFromCPU ADCGuestStatusClearDeadline
                ADCBusTriggerClock ADCSynchronizedTriggerAtConversionEnd ADCConversionCompleteFeedback ADCWatchdogFeedback
                ADCStopDuringConversion ADCHardwareLoopRetriggers ADCTriggerModeChange ADCTriggerClockInDeepSleep
                ADCIRQWakeFromDeepSleep ADCTriggerInStandby ADCGuestFIFOInterruptTiming' ;;
    board-inputs)
        sources='YuntuADCTests.cs YuntuETMRWaveformTests.cs'
        checks='ADCBoardSocket BoardPowerSocket SoCPowerPin' ;;
    can)
        sources='YuntuFlexCANTests.cs YuntuFlexCANTimerReadTests.cs YuntuFlexCANSnapshotTests.cs
                 YuntuFlexCANPadTests.cs YuntuFlexCANFDPadTests.cs YuntuFlexCANResetTests.cs
                 YuntuCANWire.cs YuntuFlexCANRxPadTests.cs YuntuFlexCANRxTests.cs
                 YuntuCANPinTrace.cs YuntuCANPinTraceTests.cs YuntuCANPeer.cs YuntuCANPeerTests.cs
                 YuntuFlexCANRxFDTests.cs YuntuFlexCANRxFDCRC.cs YuntuFlexCANRxTimingTests.cs
                 YuntuCANPair.cs YuntuCANPairTests.cs YuntuCANPairStateTests.cs YuntuCANPairFormatTests.cs
                 YuntuCANPairCollisionTests.cs YuntuCANPairFDCollisionTests.cs YuntuCANPairErrorRecoveryTests.cs'
        # Save before removing machines. Renode retains references to disposed time sources.
        checks='FlexCANReceiveMailboxBusySnapshot
                FlexCANInstances FlexCANIPCReset FlexCANSoftReset FlexCANGuestGateFault FlexCANGuestStoreMultiple
                FlexCANConfigurationProtection FlexCANGlobalMaskProtection FlexCANFreezeExitBusSynchronization
                FlexCANGuestTimerRead FlexCANGuestFlagReads FlexCANGuestMailboxUnlockTiming FlexCANGuestMailboxByteUnlock
                FlexCANGuestFIFOByteReads FlexCANGuestEnhancedFIFO
                FlexCANTimerSyncWriteCollision FlexCANFractionalProtocolClockTimer
                FlexCANFractionalProtocolClockLoopback FlexCANHighResolutionTimestamps FlexCANTimestampECC
                CAN1FirmwareLegacyFIFOFilters FlexCANLegacyFIFOInterruptRemap FlexCANLegacyFIFOFlushFlags
                FlexCANReplayMoveIn FlexCANReceiveMailboxBusy FlexCANReceiveMailboxBusyReset FlexCANReceiveMailboxIRQMask
                FlexCANClassicReplaySampleWindow FlexCANClassicReplayTimer FlexCANClassicReceiveProtocolErrors FlexCANFDProtocolException
                FlexCANFDReceiveProtocolErrors FlexCANFDReceiveRTRMask FlexCANFDCollisions
                FlexCANFaultConfinement FlexCANRecoveryEdgeFilter FlexCANLoopbackReceiveErrorCounter FlexCANPassiveSuspend
                FlexCANReceiveRAMInitialization FlexCANSerialMessageBuffers FlexCANSerialBufferECC FlexCANFIFOSerialECC
                FlexCANEnhancedFIFOECC FlexCANTransmitArbitrationECC FlexCANReceiveMailboxECC FlexCANTransmitMailboxECC
                FlexCANTransmitSerialECC FlexCANHostMailboxECC FlexCANHostMailboxECCLock FlexCANReceiveMaskECC
                FlexCANPretendedNetworkingIdentifiers FlexCANPretendedNetworkingRxRemux FlexCANPretendedNetworkingFastBusTimeout
                FlexCANPretendedNetworkingDeepSleep FlexCANSelfWake FlexCANDozeRequestDuringReception FlexCANDeepSleep
                FlexCANFilteredWake FlexCANLowPowerDrain FlexCANLowPowerTimeout
                CANBusReset CANTxPowerLoss CANFIFOReset CANLoopbackReset CANIntermission CANSharedClock CANWakeMux
                CANTxPad CANAckPad CANTxOverload CANTxAckDelimiter CANTxFractionalErrorFlag
                CANTxMissingAckActive CANTxMissingAckPassive CANTxMissingAckIsolated CANTxMissingAckThreshold
                CANFDPad CANFDTxEOF CANFDDelayCompensation CANFDErrorPad CANArbitrationPad CANTransmitRemux
                CANRxPad CANRxFormats CANRxErrors CANRxOverload CANRxCancel CANRxListen CANRxFD CANRxFDCRC CANRxTiming
                CANPairArbitration CANPairOrder CANPairQueue CANPairFormats CANPairAbort CANPairTimestamp
                CANPairReset CANPairRelease CANPairFD CANPairStuff CANPairCollision CANPairFDCollision
                CANPairErrorRecovery CANPairOverload CANPairDominant CANPinTrace CANDiagnosticPeer CANDiagnosticArbitration
                CANLightingArbitration CANPeerMuxLoss' ;;
    cpu)
        sources='YuntuCortexMTests.cs YuntuSRAMTests.cs YuntuCIMTests.cs'
        checks='CIMIdentity CIMUIDReload SRAM CortexMMPURegions CortexMExclusiveAlignment CortexMStackRegisterPrivilege
                CortexMXpsrInstructions CortexMDspGe CortexMStackLimit CortexMStackArithmetic
                CortexMWideStackTransfers CortexMStackMove CortexMIndexedStackTransfers CortexMFloatingStackTransfers
                CortexMExceptionStacking CortexMFloatingExceptionStacking CortexMFloatingExceptionReturn
                CortexMLazyFloatingPermission CortexMEagerFloatingPermission CortexMExceptionStackPrivilege' ;;
    crc)
        sources=YuntuCRCTests.cs
        checks=CRC ;;
    debug)
        sources='YuntuBreakpointTests.cs YuntuFPBTests.cs YuntuFPBRegistersTests.cs YuntuDebugStepTests.cs
                 YuntuVectorCatchTests.cs YuntuHardFaultVectorCatchTests.cs YuntuDebugMonitorTests.cs YuntuDWTTests.cs'
        # Take the snapshot before Renode retains references to disposed time sources.
        checks='BreakpointAfterSnapshot Breakpoint BreakpointInFalseIT BreakpointLockupInNMI BreakpointHaltingDebug
                FPBRegisters FPBPrivilegedAccess FPBHaltingDebug FPBFalseIT FPBPrecedesInvalidState
                DebugSingleStep DebugMonitor FaultVectorCatch HardFaultVectorCatch
                HardFaultVectorCatchStickySyndromes VectorCatchFaultStatus ResetVectorCatch ResetWhileHalted
                DWTInstructionWithDebugger' ;;
    dma)
        sources='YuntuDMATests.cs YuntuI2CAddressDMATests.cs YuntuMMIOAccountingTests.cs'
        checks='DMAInterruptTiming DMAGuestStatusReads DMAMirror DMAMinorAndMajorLinks I2C2AddressAndDataDMA RepeatedDMAAccessAccounting
                DMAAccessAccountingBeforeBusFault DMAAccessAccountingOnShortGrant
                AlwaysOnDMA DMAReload DMAReloadBusPhase DMAReloadRequestArrival DMAIndependentReloads DMAIndependentRepeats
                DMAClockControl DMAGuestGateFault DMAGateFromCPU DMASelfLink DMACyclicLinks DMACancel
                DMAResetDuringCancellation DMAErrors DMABandwidth DMAGuestRequestRelease DMAGuestRequestEnable
                DMAGuestRequestMux DMAStoreMultiple DMALoadMultiple DMATransactionInitiator DMAGuestBusErrors DMAFractionalCoreClock
                DMASimultaneousSPIRequests DMALowPowerEntry DMABursts DMARepeatedRequests' ;;
    dwt)
        sources='YuntuDWTTests.cs YuntuDWTFaultTests.cs YuntuDWTDataTransferTraceTests.cs YuntuDWTHaltingTests.cs
                 YuntuDWTLazyStackTests.cs YuntuDWTLinkedTraceTests.cs YuntuDWTNestedExceptionTraceTests.cs
                 YuntuDWTPeriodicPCTests.cs YuntuDWTPostCounterTests.cs YuntuDWTSleepTests.cs
                 YuntuDWTSleepTraceTests.cs YuntuDWTStackTests.cs YuntuITMTests.cs
                 YuntuITMSynchronizationTests.cs YuntuITMTimestampTests.cs'
        checks='DWTSnapshot DWTSleepTrace DWTPeriodicPC DWTNestedExceptionTrace
                DWTCycleCount DWTGuestCycleCount DWTCycleMatch DWTPostCounter DWTSleepCount
                DWTResetDomains DWTPrivilegedAccess DWTDebugEvent DWTInstructionWatchpoints
                DWTInstructionWithDebugger DWTInstructionDebugEvent DWTDataWatchpoints DWTDataDebugEvent
                DWTFaultedDataAccess DWTPartialDataAccess DWTPartialDataHalt DWTPartialLoadTrace
                DWTCycleHaltingDebug DWTScheduledCycleHaltingDebug DWTInstructionHaltingDebug
                DWTBranchHaltingDebug DWTExceptionReturnHaltingDebug DWTDataHaltingDebug
                DWTExceptionStackHaltingDebug DWTExceptionUnstackHaltingDebug DWTExceptionStackMonitorPriority
                DWTLazyStack DWTStackingTrace DWTUnstackingTrace DWTLazyPreservationTrace
                ITMStimulus ITMUnprivilegedStimulus ITMSynchronization ITMTimestamps
                DWTExceptionTrace DWTDataTrace DWTCycleTrace
                DWTUnstackFaultTrace DWTLinkedDataTrace DWTInstructionRangeTrace' ;;
    efm)
        sources='YuntuEFMNVRTests.cs IPKDFlashConfigurationTests.cs'
        checks='EFMMirror PFlashInstructionCollision DFlashInstructionCollision PFlashVectorCollision PFlashDataCollision DFlashDataCollision
                PFlashGuestBusyRead DFlashGuestBusyRead PFlashGuestBusyWrite DFlashGuestBusyWrite
                PFlashLaunchCollision DFlashLaunchCollision EFMGuestLaunchTimestamp EFMGuestStatusReads EFMGuestPrescalerDeadline
                EFMGuestNVRDataReads EFMGuestNVRTransfer EFMGuestInvalidWrites EFMGuestStagingOverflow
                EFMGuestWatchedPhrase EFMGuestInterruptedPhrase EFMCommandSequence
                EFMDeepSleep EFMBootSwapLowPowerWake EFMBlankPFlash PFlashProgramming PFlashGuestDeadline
                DFlashProgramming DFlashGuestDeadline EFMGuestDoneAcknowledgement EFMOperationClock
                EFMECC EFMProtection EFMNVRProtection EFMNVR EFMOTP EFMOTPAccess
                FlashReload EFMProgramProfile DFlashConfiguration EFMGuestPrescalerAndReset' ;;
    efm-nvr)
        sources=YuntuEFMNVRTests.cs
        checks=EFMNVRPersistence ;;
    emu)
        sources=YuntuEMUTests.cs
        # Save and restore the armed EMU before removing any machines.
        checks='EMU EMUZeroSyndrome EMUInterruptMonitor EMUGuestFlagTransfer' ;;
    etmr)
        sources='YuntuETMRTests.cs YuntuETMRWaveformTests.cs'
        checks='ETMRRegisterFields ETMRHeldReset ETMRResetBetweenTriggers ETMRPadResetOnEdge
                ETMRGlobalCounter ETMRSplitTimeBase ETMRCIMSync CIMTimerTiming ETMRCounterInitialSource ETMRDebugHalt
                ETMRModulusMatchReload ETMRLoadingFrequency ETMRMidpointAtInitial ETMRAndPTMRClockPhase
                ETMRGuestGateFault ETMRGuestCompareStatus ETMRGuestStoreMultiple ETMRGuestShadowLoad
                ETMRGuestChannelMask ETMRGuestPWMCompare ETMRChannelMaskMode ETMROddOutputReadback
                ETMRPadModulation ETMROutputPadMux ETMRHeldDuty ETMRBacklightReload ETMRLateBacklightAttachment
                ETMRIdleOverflow ETMRExternalClock ETMRChannelCompare ETMRCapture ETMRCaptureFilterRearm
                ETMRFaultRecovery ETMRQuadrature ETMRQuadratureOverflowDirection ETMRPairedPWM
                ETMRPairedPWMClockPhase ETMRPWMPeriodPhase ETMRTriggerPulseTiming ETMRTriggerRoutes
                ETMRFilterClockPhase ETMRDithering' ;;
    ewdg)
        sources=YuntuEWDGTests.cs
        checks='EWDGServiceWindows EWDGInputPulls EWDGSoftwareReset EWDGLockedWriteFault
                EWDGGuestService EWDGCompareStoreMultiple' ;;
    gpio)
        sources='YuntuGPIOOutputTests.cs YuntuPCTRLTests.cs YuntuDMATests.cs YuntuTMUPadTests.cs YuntuGPIOWakeTests.cs'
        checks='GPIOOutputRelease GPIOGuestOutputIRQ GPIOGuestInputEnable GPIOGuestLevelIRQConfiguration
                PCTRLGuestMuxDrive PCTRLStoreMultiple GPIOStoreMultipleToggle GPIOGuestGateFault
                GPIOEdgeDMA GPIOFilterDMA GPIOFilterPLL GPIOFilterFromCPU GPIOPulledPadWake' ;;
    hcu)
        sources=YuntuHCUTests.cs
        checks='HCURegisters HCUGuestGateFault HCUGuestCommandDeadline HCUCCM HCUUpdateCMAC HCUSM4 HCUKeyLoad HCUMissingNVR' ;;
    i2c)
        sources='YuntuI2CTests.cs YuntuI2CAddressDMATests.cs'
        checks='I2C I2C2AddressAndDataDMA' ;;
    intm)
        sources=YuntuINTMTests.cs
        checks='INTM INTMGuestFirstDeadline INTMGuestLoadMultiple INTMCoincidentGate' ;;
    linflexd)
        sources='YuntuLINFlexDTests.cs YuntuLINFlexDTimingTests.cs YuntuUCOMWire.cs YuntuUCOMWireTests.cs'
        checks='LINFlexDInstances LINFlexDGlobalControl LINFlexDSamplingFromPullUp LINFlexDConsecutivePinFrames LINFlexDQueuedReceiveReset
                LINFlexDReceiveDisconnect LINFlexDTransmitDisconnect LINFlexDAlternateRouteContinuity UCOMWire
                LINFlexDTimeoutRearm LINFlexDTimeoutReceivePhase LINFlexDQueuedTransmitSample LINFlexDQueuedOutputCompare LINFlexDQueuedDominantTimeout
                LINFlexDGuestGateFault LINFlexDGuestReceiveReads LINFlexDGuestTransmitTiming
                LINFlexDGuestTimeoutReload LINFlexDGuestTimeoutStart
                LINFlexDBaudConfiguration LINFlexDClockPhase LINFlexDFractionalBusClock
                LINFlexDConsecutiveFrames LINFlexDTransmitAbort LINFlexDTimeoutWrap LINFlexDReceiveTimeout
                LINFlexDFrameFormats LINFlexDReceiveErrors LINFlexDUARTTxDMADrain LINFlexDUARTSimultaneousDMA
                LINFlexDUARTDMAEnableTiming LINFlexDUARTDeepSleep LINFlexDUARTStandby LINFlexDUARTPowerDown' ;;
    mmio)
        sources='YuntuMMIOAccountingTests.cs YuntuDMATests.cs YuntuTMUPadTests.cs YuntuSCUTests.cs YuntuFlexCANTests.cs
                 YuntuSPITests.cs YuntuEWDGTests.cs YuntuDebugTimerTests.cs YuntuETMRTests.cs YuntuPTUTests.cs
                 YuntuADCTests.cs YuntuRTCTests.cs YuntuEFMNVRTests.cs YuntuACMPTests.cs YuntuI2CTests.cs
                 YuntuWKUTests.cs YuntuFirmwareCheck.cs YuntuRCUTests.cs YuntuINTMTests.cs YuntuEMUTests.cs'
        checks='DMAStoreMultiple DMALoadMultiple RepeatedDMAAccessAccounting DMAAccessAccountingBeforeBusFault
                DMAAccessAccountingOnShortGrant DMAGuestStatusReads GPIOStoreMultipleToggle PCTRLStoreMultiple
                EFMGuestStatusReads EFMGuestPrescalerDeadline EFMGuestNVRDataReads EFMGuestNVRTransfer
                TMUStoreMultiple IPCStoreMultiple SCUStoreMultiple FlexCANGuestStoreMultiple
                FlexCANGuestFIFOByteReads FlexCANGuestEnhancedFIFO SPI4GuestTxDMAEnable SPI4GuestTxDMAWatermark
                SPI4GuestRxDMAWatermark EWDGCompareStoreMultiple WDGGuestStoreMultiple
                ETMRGuestStoreMultiple PTUStoreMultiple ADCGuestTimingStoreMultiple ADCGuestReadyTiming
                ADCGuestFIFOInterruptTiming ADCGuestFIFOResume CIMTriggerStoreMultiple
                I2CGuestMasterStatusAcknowledge I2CGuestTargetRxDMAEnable I2CGuestTargetAddressStallTimeout
                PCUStoreMultiple WKUFlagLoadMultiple WKUGuestAcknowledgement
                INTMGuestLoadMultiple INTMGuestFirstDeadline EMUGuestFlagTransfer EMUInterruptMonitor
                CIMControlTiming CIMTimerTiming RTCAlarmAndEnableWrites' ;;
    nvic)
        sources='YuntuCortexMTests.cs YuntuDebugInterruptMaskTests.cs YuntuExceptionEventTests.cs YuntuTMUPadTests.cs
                 YuntuNVICPreemptionTests.cs YuntuDebugExceptionStepTests.cs YuntuDebugRegisterTests.cs YuntuLateArrivalTests.cs'
        # FPUInterrupt snapshots the emulation before any machines have been removed.
        checks='FPUInterrupt CIMFPUInterruptTiming CortexMIdentification NVICInterruptRange NVICExternalPending NVICPendingWhileActive
                NVICSystemPendingClear NVICExternalInterruptReturn CortexMBasepri CortexMFaultmaskPriority
                CFSRSubwordWrite ExternalNMI DebugInterruptMask NVICHandlerPreemption CortexMWfe ExceptionEntryEvent
                DebugRegisterTransfers DebugMaskPreemption DebugMonitorLateArrival ExternalIRQLateArrival
                CortexMExceptionExclusiveMonitor CortexMResetExclusiveMonitor CortexMResetLinkRegister DebugExceptionStep' ;;
    pcu)
        sources='YuntuFirmwareCheck.cs YuntuRCUTests.cs'
        checks='PCUInterruptTiming PCUStoreMultiple PCUHighVoltage PCUSupply PCUPowerOnTiming PCUSupplyRamp PCUInterrupt' ;;
    ptu)
        sources=YuntuPTUTests.cs
        checks='PTU PTUConcurrentClockChange PTUFractionalPLLDeadline PTUGuestStatus PTUGuestGateFault PTUStoreMultiple' ;;
    rcu)
        sources='YuntuFirmwareCheck.cs YuntuRCUTests.cs YuntuRCUDeepSleepTests.cs'
        checks='WFIRequestTiming RCUDeepSleepEntry PowerDownEntryIRQ LowPowerAcknowledgeTimeout LowPowerTimeoutRearm
                RCUCoincidentReset GPIOWakeFromLowPower RCUStandbyPin RCUPowerDownPinRetention PCUHighVoltage
                RCUResetPin RCUPowerOn RCUTimedPinConfiguration PCUInterruptTiming PCUInterrupt' ;;
    rtc)
        sources=YuntuRTCTests.cs
        checks='RTC RTCPowerDown RTCAlarmPowerDown RTCOverflowPowerDown RTCAlarmDeepSleep RTCGuestTiming
                RTCAlarmAndEnableWrites RTCGuestGateFault RTCOverflow RTCClockInputPad RTCDebugHalt RTCCompensationRewrite' ;;
    scu)
        sources='YuntuSCUTests.cs YuntuClockRuntimeTests.cs'
        checks='ClockRuntime PLLLockFromCPU SCUPLLLockStatusFromCPU SCUStatusMirror IPCStoreMultiple SCUStoreMultiple
                SysTickClockChanges SysTickReload SysTickDebuggerCountFlag SysTickInterruptSwitch SysTickGuestFirstInterrupt
                SCUClockOutput SCUFractionalPLLClockOutput SysTickFractionalPeriods LowPowerClocks SXOSCStartup
                FIRCStartup SIRCStartup FXOSCBypass FXOSCBypassInputChanges FXOSCGain FXOSCStartup
                CMUDividedClock CMUClockLoss CMUReferenceClockLoss' ;;
    spi-model)
        sources='YuntuSPITests.cs YuntuSPISlaveTests.cs'
        checks='SPI4SlavePads SPI4SlavePadResetDMA SPI4AutomaticSlavePads SPIPolarity SPIAlternatePads SPI0FractionalPLLMasterPads
                SPILinkTimedClockGate SPISlaveBitOrder SPI4GuestFrameAcknowledge SPI4GuestReceiveRead SPI4GuestStatusReads
                SPISlaveClock SPISlaveCommandFIFO SPISlaveReceiveMatch SPISlaveFrames SPI4SlaveDMAClockGate
                SPI4SlaveReceiveTriggerReset SPI4Mode0SlavePads SPI4DualSlavePads SPI0QuadSlavePads
                SPI4DMABandwidth SPILinkPins SPILinkTimedDataRemux SPILinkTimedWords SPILinkTimedPartialOctets
                SPILinkTimedPartialRelease SPILinkMidOctetReleaseDMA SPILinkMidOctetDisableDMA
                SPILinkMidOctetResetDMA SPILinkMidOctetRemuxDMA SPILinkTimedReset
                SPI4GuestReceiveOverflowIRQTiming SPI4GuestGateFault SPI4GuestRxDMAWatermark SPI4GuestTxDMAEnable
                SPI4GuestTxDMAWatermark SPI0MasterPads SPI0GuestMasterStart SPI0GuestReceiveResume SPI0Mode3MasterPads
                SPI0DualMasterPads SPI0QuadMasterPads SPI0MasterPadRestart SPI0MasterPadClockSourceSwitch
                SPI0MasterPadDMAClockSourceSwitch SPI0VirtualTargetReceiveClockPhase SPI0MasterPCSReleaseRestart SPIInstances' ;;
    timers)
        sources='YuntuDebugTimerTests.cs YuntuTMRTests.cs YuntuLowPowerTimerTests.cs'
        checks='DebugTimerHalt PTMRReloadPhase PTMRQueuedTimeoutAfterReset PTMRQueuedTimeoutAfterGate
                PTMRReset PTMRResetOnTrigger PTMRTimeoutBeforeTrigger PTMRBusDividers PTMRFractionalPLLDeadline
                PTMRCurrentValue PTMRGuestGateFault PTMRGuestFirstIRQ PTMRGuestChannelFirstIRQ
                PTMRGuestCurrentValue PTMRGuestCurrentValueWrite PTMRGuestReloadTiming PTMRGuestAcknowledge
                WDGClockPhase WDGQueuedTimeoutAfterService
                HighRateTimerReload WDGGuestTiming TMR TMRGuestCounterReads TMRGuestFirstIRQ TMRGuestGateFault
                LowPowerTimer LowPowerTimerWake LowPowerTimerPulseWake LowPowerTimerGuestTiming
                LowPowerTimerGuestCounterLatch LowPowerTimerGuestFirstIRQ LowPowerTimerGuestCompareTiming LowPowerTimerGuestGateFault
                LowPowerTimerDisableDuringFilter' ;;
    tmu)
        sources=YuntuTMUPadTests.cs
        checks='TMUPads CIMTriggerFromCPU CIMTriggerStoreMultiple TMURouteFromCPU TMUStoreMultiple
                TMUPadPullFromCPU PCTRLStoreMultiple TMUGateFromCPU TMUGuestGateFault TMURoutesInLowPower' ;;
    trng)
        sources=YuntuTRNGTests.cs
        checks='TRNG TRNGGuestEnableTiming TRNGGuestReadTiming' ;;
    wdg)
        sources=YuntuDebugTimerTests.cs
        checks='WDGClockPhase WDGGuestTiming WDGGuestStoreMultiple WDGConfigurationLocks WDGRefreshWindow
                WDGInvalidAPBAccess WDGFullWidthCounter WDGQueuedTimeoutAfterService WDGOscillator WDGDeepSleep' ;;
    wku)
        sources=YuntuWKUTests.cs
        checks='WKUPowerDown WKUResetPinWake WKU WKUGuestAcknowledgement WKUGuestGateFault WKUPackageResetPinWake
                WKUFlagLoadMultiple' ;;
    adc)
        sources=YuntuADCFirmwareTests.cs
        firmware_checks='OriginalSupply OriginalThermistor' ;;
    boot)
        sources='YuntuFirmwareCheck.cs YuntuRCUTests.cs YuntuPTMRFirmwareTests.cs'
        firmware_checks='RCUFirmwareBootState OriginalPTMRTick' ;;
    efm-banks) firmware_checks='EFMGuestSwapProfile EFMBootEraseProfile' ;;
    efm-driver) firmware_checks='OriginalFlashStartup' ;;
    efm-recovery)
        firmware_checks='EFMInterruptProgram EFMInterruptSwap EFMRetrySwap EFMReopenSwap' ;;
    ivi-off) firmware_checks=IviOffAfterQuietNetworkRelease ;;
    probe)
        sources=YuntuFirmwareCheck.cs
        firmware_checks=BootProbe ;;
    reset)
        sources='YuntuFirmwareCheck.cs YuntuRCUTests.cs'
        firmware_checks='RCUFirmwareEarlyWatchdog RCUFirmwareRestart RCUFirmwareLowPowerAcknowledge RCUFirmwareInterruptedPowerDown RCUFirmwareWatchdog' ;;
    spi)
        sources=YuntuSPIFirmwareTests.cs
        firmware_checks='OriginalSPIDMA OriginalSPIDMAPartialSelection' ;;
    backlight) firmware_checks=BacklightReplay ;;
    lighting) firmware_checks=CANLightingReplay ;;
    ucom) firmware_checks='UCOMHeartbeatRecovery UCOMFrameErrorRecovery UCOMResetRequest UCOMStreamReset' ;;
    wake)
        sources='YuntuFirmwareCheck.cs YuntuWKUFirmwareTests.cs'
        firmware_checks='OriginalWKU OriginalPowerDownCancellation' ;;
    *) printf 'Unknown Renode test suite: %s\n' "$suite" >&2; exit 2 ;;
esac

can_sources='YuntuCANWire.cs YuntuCANPinTrace.cs YuntuCANPeer.cs'
ucom_sources='YuntuUCOMWire.cs YuntuUCOMPeer.cs'
case "$suite" in
    efm|efm-banks|efm-driver|efm-recovery) sources="$sources YuntuEFMFlashTests.cs YuntuFlashProfile.cs" ;;
    backlight|ivi-off|lighting|ucom) sources="$can_sources $ucom_sources YuntuCANLightingTests.cs" ;;
esac

if [ -n "$firmware_checks" ]; then
    [ "$#" -eq 4 ] || usage
    check_image "$3" 1048576 PFlash
    check_image "$4" 262144 DFlash
else
    [ "$#" -le 2 ] || usage
fi

renode=${2:-${RENODE:-renode}}
test_dir=$(CDPATH= cd -- "$(dirname "$0")" && pwd)
scratch=$(mktemp -d "${TMPDIR:-/tmp}/ipk-renode-test.XXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
printf '[general]\nhistory-path = %s/history\n' "$scratch" > "$scratch/renode.conf"
script="$scratch/$suite.resc"

# The recovery tests load their own persistent copies. All other firmware checks
# start from the two original images with persistence disabled.
case "$suite" in
    efm-banks|efm-recovery) persistent=true ;;
    *) persistent=false ;;
esac

emit_check() {
    printf 'mach create "%s"\nmachine LoadPlatformDescription $ORIGIN/mcu/ytm32b1me05.repl\n' "$1"
    case "$1" in
        CIMIdentity-Loaded)
            printf '\000\001\002\003\004\005\006\007\010\011\012\013\014\015\016\017' > "$scratch/CIM identity.bin"
            printf 'sysbus.cim LoadUID "%s/CIM identity.bin"\n' "$scratch" ;;
        I2C|I2CGuest*)
            printf '%s\n' 'machine LoadPlatformDescriptionFromString """' \
                'i2c0:' '    TargetPeer: i2c1' 'i2c1:' '    TargetPeer: i2c0' \
                'target: I2C.YuntuI2CTestTarget @ i2c0 0x50' \
                'lowTenBitTarget: I2C.YuntuI2CTestTarget @ i2c0 0xa050' \
                'highTenBitTarget: I2C.YuntuI2CTestTarget @ i2c0 0x253' '"""' ;;
        ETMROddOutputReadback)
            printf '%s\n' 'machine LoadPlatformDescriptionFromString """' \
                'etmrNominal: Timers.YuntuEnhancedTimer @ sysbus 0x40200000' \
                '    clocks: ipc' '    clockIndex: 74' '    dma: dma' '    dmaRequest: 20' \
                '    separateDmaChannels: true' '    quadratureDecoder: true' \
                '    mirrorOddOutputReadback: false' '"""' ;;
        SPIInstances|SPI0MasterPCSReleaseRestart|SPI0VirtualTargetReceiveClockPhase)
            printf '%s\n' 'machine LoadPlatformDescriptionFromString """' 'target0: SPI.YuntuSPITestTarget @ spi0 0'
            if [ "$1" != SPI0VirtualTargetReceiveClockPhase ]; then
                printf '%s\n' 'target1: SPI.YuntuSPITestTarget @ spi0 1'
            fi
            if [ "$1" = SPIInstances ]; then
                printf '%s\n' 'target2: SPI.YuntuSPITestTarget @ spi2 0' 'target4: SPI.YuntuSPITestTarget @ spi4 0'
            fi
            printf '%s\n' '"""' ;;
    esac
    if [ -n "$firmware_checks" ]; then
        if [ "$persistent" = false ]; then
            printf 'sysbus.efm LoadProgramFlash "%s/pflash.bin" %s false\n' "$scratch" "$remap"
            printf 'sysbus.efm LoadDataFlash "%s/dflash.bin" false\n' "$scratch"
        fi
        printf 'cpu VectorTableOffset 0\n'
    fi
    case "$suite:$1" in
        mmio:PTUStoreMultiple|ptu:PTUStoreMultiple|ptu:PTUGuest*) printf 'cpu Clocked true\n' ;;
        mmio:EWDGCompareStoreMultiple|mmio:WDGGuestStoreMultiple|mmio:ETMRGuestStoreMultiple) ;;
        board-inputs:BoardPowerSocket|board-inputs:SoCPowerPin|timers:TMR|timers:LowPowerTimer|ptu:*) printf 'cpu Clocked false\n' ;;
        timers:TMRGuest*|timers:LowPowerTimer*|scu:LowPowerClocks|ewdg:*|wdg:*) ;;
        cpu:*|debug:*|dwt:*|etmr:ETMRGuest*|etmr:ETMRDebugHalt|etmr:CIMTimerTiming|nvic:*|timers:DebugTimerHalt|ucom:*|ivi-off:*|backlight:*|lighting:*) ;;
        etmr:*) printf 'cpu Clocked false\n' ;;
        *) printf 'cpu IsHalted true\n' ;;
    esac
    printf 'machine CheckYuntu%s\nemulation RemoveMachine "%s"\necho "IPK completed %s"\n' "$2" "$1" "$1"
    printf 'IPK completed %s\n' "$1" >> "$scratch/expected"
}

emit_backlight_check() {
    printf '\000' > "$scratch/$1.bin"
    emit_check "$1" "$2 \"$scratch/$1.bin\""
}

emit_variants() {
    method=$1
    shift
    for variant do
        emit_check "$method-$variant" "$method \"$variant\""
    done
}

ln -s "$test_dir/.." "$scratch/mcu"
if [ -n "$firmware_checks" ]; then
    cp -- "$3" "$scratch/pflash.bin"
    cp -- "$4" "$scratch/dflash.bin"
    chmod u+w "$scratch/pflash.bin" "$scratch/dflash.bin"
fi

write_script() {
    # Compile the platform once per process, then give each check a fresh machine.
    : > "$scratch/expected"
    {
        printf 'include'
        for source in "$scratch"/mcu/IPK*.cs "$scratch"/mcu/Yuntu*.cs; do
            printf ' $ORIGIN/mcu/%s' "${source##*/}"
        done
        # These tests use internal pin transitions or low-power participants.
        case "$suite" in
            i2c|mmio|rcu) ;;
            *) printf '\ninclude' ;;
        esac
        for source in $sources; do printf ' $ORIGIN/mcu/tests/%s' "$source"; done
        printf '\nlogLevel 3\n'
        for check in $checks; do
            case "$check" in
                SoCPowerPin) emit_check "$check" "$check \"$scratch/soc-power.sock\"" ;;
                ADCBoardSocket) emit_check "$check" "$check \"$scratch/gpio.sock\"" ;;
                BoardPowerSocket) emit_check "$check" "$check \"$scratch/power.sock\"" ;;
                WKUPackageResetPinWake)
                    emit_check "$check-Disabled" "$check false"
                    emit_check "$check-Enabled" "$check true" ;;
                CIMIdentity)
                    emit_check "$check-Loaded" "$check true"
                    emit_check "$check-Default" "$check false" ;;
                CortexMStackLimit) emit_variants "$check" sub-usagefault push-usagefault sub-hardfault ;;
                CortexMStackArithmetic)
                    emit_variants "$check" plain-immediate modified-immediate flag-setting shifted-register negative-addend short-negative-addend ;;
                CortexMWideStackTransfers) emit_variants "$check" push-multiple pop-multiple push-single pop-single ;;
                CortexMStackMove) emit_variants "$check" narrow-psp wide-psp wide-msp ;;
                CortexMIndexedStackTransfers) emit_variants "$check" store-byte load-signed-halfword store-doubleword load-doubleword ;;
                CortexMFloatingStackTransfers) emit_variants "$check" vpush vpop ;;
                CortexMExceptionStacking) emit_variants "$check" PSP MSP HardFault deferred exact aligned ;;
                CortexMFloatingExceptionStacking)
                    emit_variants "$check" eager-exact eager-overflow lazy-exact lazy-integer-overflow lazy-floating-overflow ;;
                CortexMFloatingExceptionReturn)
                    emit_variants "$check" eager-privileged eager-unprivileged lazy-saved-unprivileged lazy-live-unprivileged ;;
                CortexMLazyFloatingPermission) emit_variants "$check" privileged-restricted unprivileged-full unprivileged-restricted ;;
                CortexMEagerFloatingPermission) emit_variants "$check" privileged-restricted unprivileged-restricted disabled-escalated ;;
                CortexMExceptionStackPrivilege) emit_variants "$check" privileged-basic unprivileged-basic unprivileged-eager ;;
                DWTSnapshot|DWTSleepTrace|DWTPeriodicPC|DWTNestedExceptionTrace)
                    # Exclude disposed time sources from the snapshot, keeping the compiled platform.
                    printf 'Clear\n'
                    emit_check "$check" "$check" ;;
                DWTInstructionDebugEvent)
                    emit_check "$check-Running" "$check false"
                    emit_check "$check-WFI" "$check true" ;;
                DWTPrivilegedAccess)
                    emit_check "$check-Read" "$check false"
                    emit_check "$check-Write" "$check true" ;;
                DWTDataDebugEvent|DWTDataHaltingDebug)
                    emit_check "$check-Store" "$check false"
                    emit_check "$check-Load" "$check true" ;;
                DWTPartialDataAccess)
                    emit_check "$check-MemManage" "$check false"
                    emit_check "$check-BusFault" "$check true" ;;
                DWTLazyStack)
                    emit_check "$check-Monitor" "$check false"
                    emit_check "$check-Halt" "$check true" ;;
                Breakpoint)
                    emit_check "$check-Monitor" "$check true false"
                    emit_check "$check-Disabled" "$check false false"
                    emit_check "$check-Masked" "$check true true" ;;
                DebugMonitor)
                    emit_check "$check-Pending" "$check false"
                    emit_check "$check-Repend" "$check true" ;;
                FPBHaltingDebug)
                    emit_check "$check-Narrow" "$check false"
                    emit_check "$check-Wide" "$check true" ;;
                FPBFalseIT)
                    emit_check "$check-Halt" "$check false"
                    emit_check "$check-Monitor" "$check true" ;;
                FaultVectorCatch)
                    emit_check "$check-Match" "$check true true"
                    emit_check "$check-Disabled" "$check false true"
                    emit_check "$check-Mismatch" "$check true false" ;;
                HardFaultVectorCatchStickySyndromes)
                    emit_check "$check-Retained" "$check false false"
                    emit_check "$check-Cleared" "$check true false"
                    emit_check "$check-VectorError" "$check true true" ;;
                VectorCatchFaultStatus)
                    emit_check "$check-Retained" "$check false"
                    emit_check "$check-Cleared" "$check true" ;;
                DebugExceptionStep)
                    emit_check "$check-NMI" "$check true"
                    emit_check "$check-SVC" "$check false" ;;
                ExternalIRQLateArrival)
                    emit_check "$check-HigherGroup" "$check false"
                    emit_check "$check-SameGroup" "$check true" ;;
                ExceptionEntryEvent)
                    emit_check "$check-SVC" "$check false"
                    emit_check "$check-TailChain" "$check true" ;;
                ETMRBacklightReload|ETMRLateBacklightAttachment|ETMRFaultRecovery|ETMRPairedPWM|ETMRPairedPWMClockPhase|ETMRDithering)
                    emit_backlight_check "$check" "$check" ;;
                EWDGGuestService)
                    emit_check "$check-Late" "$check true"
                    emit_check "$check-OnTime" "$check false" ;;
                EFMGuestPrescalerAndReset)
                    emit_check "$check-POR" "$check false"
                    emit_check "$check-LVD" "$check true" ;;
                EFMNVR|EFMOTP)
                    emit_check "$check" "$check \"$scratch/$check.bin\"" ;;
                DFlashConfiguration)
                    emit_check "$check" "$check \"$scratch/$check\"" ;;
                EFMNVRPersistence)
                    emit_check "$check-Customer-$reopening" "$check true $reopening \"$scratch\""
                    emit_check "$check-OTP-$reopening" "$check false $reopening \"$scratch\"" ;;
                FlexCANLowPowerDrain)
                    emit_check "$check-TX-DeepSleep" "$check true 0"
                    emit_check "$check-RX-DeepSleep" "$check false 0"
                    emit_check "$check-RX-Standby" "$check false 3"
                    emit_check "$check-TX-PowerDown" "$check true 1" ;;
                *) emit_check "$check" "$check" ;;
            esac
        done
        for bank in ${2:-A B}; do
            if [ "$bank" = A ]; then remap=false; else remap=true; fi
            for check in $1; do
                case "$check" in
                    BootProbe) emit_check "$check-$bank" "$check $remap 500 true true" ;;
                    IviOffAfterQuietNetworkRelease)
                        emit_check "$check-$bank-ACK" "$check $remap true"
                        emit_check "$check-$bank-Timeout" "$check $remap false" ;;
                    BacklightReplay) emit_backlight_check "$check-$bank" "$check" ;;
                    CANLightingReplay)
                        emit_check "$check-$bank-pins" "$check true"
                        emit_check "$check-$bank-bridge" "$check false" ;;
                    OriginalSPIDMA*)
                        for ns in 2000 800; do emit_check "$check-$bank-$ns" "$check $remap $ns"; done ;;
                    RCUFirmwareWatchdog)
                        if [ "$bank" = A ]; then mode=Interrupt; else mode=Diagnostic; fi
                        emit_check "$check-$bank" "$check$mode" ;;
                    EFMBootEraseProfile)
                        if [ "$bank" = B ]; then emit_check "$check-$bank" "$check \"$scratch\""; fi ;;
                    EFMGuestSwapProfile|EFMInterruptProgram|EFMInterruptSwap|EFMRetrySwap|EFMReopenSwap)
                        emit_check "$check-$bank" "$check $remap \"$scratch\"" ;;
                    *) emit_check "$check-$bank" "$check $remap" ;;
                esac
            done
        done
        printf 'quit\n'
    } > "$script"
}

# Renode can exit successfully when the Monitor fails to load a script.
check_results() {
    [ -s "$scratch/expected" ] && grep '^IPK completed ' "$scratch/run.log" | tr -d '\r' | cmp -s "$scratch/expected" -
}

run_checks() {
    write_script "$@"
    if TMPDIR="$scratch" "$renode" --plain --disable-gui --console --config "$scratch/renode.conf" \
        "$script" </dev/null > "$scratch/run.log" 2>&1 \
        && ! grep -Fq 'There was an error executing' "$scratch/run.log" && check_results; then
        cat "$scratch/run.log"
    else
        cat "$scratch/run.log" >&2
        exit 1
    fi
}

if [ "$suite" = efm-banks ]; then
    # The second process must boot the bank selected by the first.
    run_checks "$firmware_checks" A
    run_checks "$firmware_checks" B
elif [ "$persistent" = true ]; then
    # Reopen both profiles in a fresh Renode process at each persistence boundary.
    for phase in $firmware_checks; do run_checks "$phase"; done
elif [ "$suite" = efm-nvr ]; then
    for reopening in false true; do run_checks ""; done
else
    run_checks "$firmware_checks"
fi

if [ -n "$firmware_checks" ]; then
    cmp -- "$3" "$scratch/pflash.bin"
    cmp -- "$4" "$scratch/dflash.bin"
fi
