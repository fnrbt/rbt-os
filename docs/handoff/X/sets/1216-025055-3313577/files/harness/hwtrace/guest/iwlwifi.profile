# Intel iwlwifi (22000 / AX210 families) trace guest.  FW_FILES may be
# overridden from the environment (e.g. the AX211 so-a0-gf-a0 image + pnvm).
MODS=(lib/crypto/libarc4 net/wireless/cfg80211 net/mac80211/mac80211 crypto/ccm crypto/cmac
      drivers/net/wireless/intel/iwlwifi/iwlwifi drivers/net/wireless/intel/iwlwifi/mvm/iwlmvm)
read -r -a FW <<<"${FW_FILES:-intel/iwlwifi/iwlwifi-cc-a0-77.ucode.zst}"
FW+=(regulatory.db regulatory.db.p7s)
BINS=(iw)
GUEST=iwlwifi.sh
