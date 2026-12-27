# shellcheck shell=bash
# One firmware manifest for both hosts. Only the GF radio requires PNVM.
iwl_platform() {
    WF_PNVM=
    case $1 in
        7265d) WF_MODEL=7265D; WF_UCODE=iwlwifi-7265D-29.ucode; WF_VERIFY='7265D RT DMA verified:' ;;
        8260) WF_MODEL=8260; WF_UCODE=iwlwifi-8000C-36.ucode; WF_VERIFY='8260 RT DMA verified:' ;;
        8265) WF_MODEL=8265; WF_UCODE=iwlwifi-8265-36.ucode; WF_VERIFY='8265 RT DMA verified:' ;;
        ax200) WF_MODEL=AX200; WF_UCODE=iwlwifi-cc-a0-77.ucode; WF_VERIFY='AX200 context v1 verified:' ;;
        ax210|adl-p|adl-s)
            local family=so
            WF_MODEL=AX211
            if [[ $1 = ax210 ]]; then family=ty; WF_MODEL=AX210; fi
            WF_UCODE=iwlwifi-$family-a0-gf-a0-89.ucode
            WF_PNVM=iwlwifi-$family-a0-gf-a0.pnvm
            WF_VERIFY='PNVM verified:' ;;
        *) echo "unknown IWL_PLATFORM: $1" >&2; return 1 ;;
    esac
}
