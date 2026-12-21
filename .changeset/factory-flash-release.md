---
"tempo": minor
---
Every OTA release now also publishes `tempo-factory-flash.tar`: the Secure Boot signed USB flash set and its `sdkconfig`, for the one-time flash at factory lockdown. The factory Mac downloads it with `gh release download` instead of building and signing it locally, so the Secure Boot release key no longer has to leave GitHub.
