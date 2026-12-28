# Fixtures

Except for the two refrigerators, the folders hold the appliance descriptions, profiles, states and energy readings that Home Assistant uses to test its
`lg_thinq` integration, copied unchanged from `tests/components/lg_thinq/fixtures` of
[home-assistant/core](https://github.com/home-assistant/core) at commit `ea9897aef30e4dba8ccfc4f93ad78e4a3d293d45`
(Apache-2.0, see `tools/third-party-notices/licenses/Apache-2.0.txt`).

`refrigerator` is composed: the structure is what `thinqconnect` 1.0.14 reads, the ranges and most values are those of the
example in LG's refrigerator profile documentation. `refrigerator_documented` holds the profile and the state that LG's
[API documentation](https://smartsolution.developer.lge.com/en/apiManage/thinq_connect) gives as examples.

`thinqconnect.json` is what Home Assistant's library makes of them. The unchanged `thinqconnect` 1.0.14 from PyPI
(Apache-2.0) read each folder through its Home Assistant bridge (`HABridge`) with Celsius as the preferred unit:
`values` holds every state with a value, and `commands` holds calls on the bridge with the control payloads it sent.
